package app

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func newLootTestServer(t *testing.T, handler http.HandlerFunc) *Server {
	t.Helper()
	upstream := httptest.NewServer(handler)
	t.Cleanup(upstream.Close)
	server, err := New(filepath.Join(t.TempDir(), "settings.json"))
	if err != nil {
		t.Fatal(err)
	}
	settings := server.settings.get()
	settings.AirgetlamURL = upstream.URL
	if err := server.settings.put(settings); err != nil {
		t.Fatal(err)
	}
	return server
}

func TestLootSnapshotsPreserveClientVisibilityAndRemoval(t *testing.T) {
	firstID, secondID := `adapter|192.0.2.1`, `adapter|192.0.2.2`
	visible := true
	item := json.RawMessage(`{"entity_id":"9007199254740993","client_id":"adapter|192.0.2.1","character_id":"4503599627000001","position_known":true,"info":{"item_id":4001,"item_name_english":"Test Sword","amount":2,"region":123,"x":10,"y":20}}`)
	server := newLootTestServer(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/v2/clients":
			writeJSON(w, http.StatusOK, map[string]any{"version": 2, "clients": []lootClient{
				{ID: firstID, Name: "First"}, {ID: secondID, Name: "Second"},
			}})
		case "/api/v2/state":
			id := r.URL.Query().Get("client")
			if r.URL.Query().Get("topics") != "loot" || id != firstID && id != secondID {
				t.Errorf("incorrect snapshot selection: %s", r.URL)
			}
			items := []json.RawMessage{}
			if visible && id == firstID {
				items = append(items, item)
			}
			writeJSON(w, http.StatusOK, lootState{
				Version: 2, ClientID: id, Active: true, ServerTime: time.Now().UTC(),
				GroundLoot: items, GroundLootTruncated: id == firstID,
			})
		default:
			t.Errorf("unexpected upstream path: %s", r.URL.Path)
		}
	})
	for _, present := range []bool{true, false} {
		visible = present
		response := httptest.NewRecorder()
		server.ServeHTTP(response, httptest.NewRequest(http.MethodGet, "/api/loot", nil))
		var result struct {
			Clients []lootClient `json:"clients"`
		}
		if err := json.Unmarshal(response.Body.Bytes(), &result); err != nil {
			t.Fatal(err)
		}
		if response.Code != http.StatusOK || len(result.Clients) != 2 || result.Clients[0].State == nil || result.Clients[1].State == nil {
			t.Fatalf("unexpected result: status=%d body=%s", response.Code, response.Body)
		}
		first, second := result.Clients[0], result.Clients[1]
		if first.ID != firstID || first.Name != "First" || !first.State.GroundLootTruncated || len(second.State.GroundLoot) != 0 {
			t.Fatalf("client attribution or truncation lost: %s", response.Body)
		}
		if present {
			if len(first.State.GroundLoot) != 1 || string(first.State.GroundLoot[0]) != string(item) {
				t.Fatalf("item data or exact entity ID lost: %s", response.Body)
			}
		} else if len(first.State.GroundLoot) != 0 {
			t.Fatalf("removed item remained visible: %s", response.Body)
		}
	}
}

func TestLootHidesUnavailableClientsWithoutLosingHealthyOnes(t *testing.T) {
	for _, condition := range []string{"stopped", "degraded", "identity", "capture_error", "upstream_error", "missing_loot", "mismatched_client"} {
		t.Run(condition, func(t *testing.T) {
			server := newLootTestServer(t, func(w http.ResponseWriter, r *http.Request) {
				if r.URL.Path == "/api/v2/clients" {
					writeJSON(w, http.StatusOK, map[string]any{"version": 2, "clients": []lootClient{{ID: "healthy"}, {ID: "unavailable"}}})
					return
				}
				id := r.URL.Query().Get("client")
				state := lootState{Version: 2, ClientID: id, Active: true, ServerTime: time.Now().UTC(), GroundLoot: []json.RawMessage{json.RawMessage(`{"entity_id":"1","info":{"item_id":10}}`)}}
				if id == "unavailable" {
					switch condition {
					case "stopped":
						state.Active = false
					case "degraded":
						state.Degraded, state.DegradedReason = true, "lost packets"
					case "identity":
						state.IdentityConflict = true
					case "capture_error":
						state.CaptureError = "adapter unavailable"
					case "upstream_error":
						http.Error(w, "unavailable", http.StatusServiceUnavailable)
						return
					case "missing_loot":
						state.GroundLoot = nil
					case "mismatched_client":
						state.ClientID = "healthy"
					}
				}
				writeJSON(w, http.StatusOK, state)
			})
			response := httptest.NewRecorder()
			server.ServeHTTP(response, httptest.NewRequest(http.MethodGet, "/api/loot", nil))
			var result struct {
				Clients []lootClient `json:"clients"`
			}
			if err := json.Unmarshal(response.Body.Bytes(), &result); err != nil {
				t.Fatal(err)
			}
			if response.Code != http.StatusOK || len(result.Clients) != 2 || result.Clients[0].State == nil || len(result.Clients[0].State.GroundLoot) != 1 {
				t.Fatalf("healthy client lost: %d %s", response.Code, response.Body)
			}
			bad := result.Clients[1]
			if bad.State != nil && len(bad.State.GroundLoot) != 0 {
				t.Fatalf("unsafe state retained items: %s", response.Body)
			}
			if bad.State == nil && bad.Error == "" {
				t.Fatalf("missing state did not explain failure: %s", response.Body)
			}
		})
	}
}

func TestLootRejectsInvalidDiscovery(t *testing.T) {
	for _, data := range []string{
		`not JSON`,
		`{"version":1,"clients":[]}`,
		`{"version":2}`,
		`{"version":2,"clients":[{"id":""}]}`,
		`{"version":2,"clients":[{"id":"same"},{"id":"same"}]}`,
	} {
		t.Run(data, func(t *testing.T) {
			server := newLootTestServer(t, func(w http.ResponseWriter, r *http.Request) {
				_, _ = w.Write([]byte(data))
			})
			response := httptest.NewRecorder()
			server.ServeHTTP(response, httptest.NewRequest(http.MethodGet, "/api/loot", nil))
			if response.Code != http.StatusBadGateway || strings.TrimSpace(response.Body.String()) == "" {
				t.Fatalf("invalid discovery appeared successful: %d %s", response.Code, response.Body)
			}
		})
	}
}
