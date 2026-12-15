package app

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"sync"
	"time"
)

type lootClient struct {
	ID          string     `json:"id"`
	IP          string     `json:"ip"`
	CharacterID string     `json:"character_id,omitempty"`
	Name        string     `json:"name,omitempty"`
	State       *lootState `json:"state,omitempty"`
	Error       string     `json:"error,omitempty"`
}

type lootState struct {
	Version             int               `json:"version"`
	ClientID            string            `json:"client_id"`
	Active              bool              `json:"active"`
	Degraded            bool              `json:"degraded"`
	DegradedReason      string            `json:"degraded_reason"`
	IdentityConflict    bool              `json:"identity_conflict"`
	CaptureError        string            `json:"capture_error"`
	ServerTime          time.Time         `json:"server_time"`
	GroundLoot          []json.RawMessage `json:"ground_loot"`
	GroundLootTruncated bool              `json:"ground_loot_truncated"`
}

func (s *Server) fetchLootJSON(ctx context.Context, origin, path string, query url.Values, target any) error {
	base, err := url.Parse(origin)
	if err != nil {
		return fmt.Errorf("Airgetlam URL: %w", err)
	}
	base.Path, base.RawQuery = path, query.Encode()
	request, err := http.NewRequestWithContext(ctx, http.MethodGet, base.String(), nil)
	if err != nil {
		return fmt.Errorf("Airgetlam request: %w", err)
	}
	response, err := s.client.Do(request)
	if err != nil {
		return fmt.Errorf("Could not reach Airgetlam: %w", err)
	}
	defer response.Body.Close()
	if response.StatusCode != http.StatusOK {
		return fmt.Errorf("Airgetlam returned %s for %s", response.Status, path)
	}
	const maxLootBody = 8 << 20
	data, err := io.ReadAll(io.LimitReader(response.Body, maxLootBody+1))
	if err != nil {
		return fmt.Errorf("Could not read Airgetlam loot data: %w", err)
	}
	if len(data) > maxLootBody {
		return fmt.Errorf("Airgetlam loot response exceeds 8 MiB")
	}
	if err := json.Unmarshal(data, target); err != nil {
		return fmt.Errorf("Invalid Airgetlam loot response: %w", err)
	}
	return nil
}

func (s *Server) serveLoot(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	w.Header().Set("Cache-Control", "no-store")
	ctx, cancel := context.WithTimeout(r.Context(), 6*time.Second)
	defer cancel()
	origin := s.settings.get().AirgetlamURL
	var discovery struct {
		Version int          `json:"version"`
		Clients []lootClient `json:"clients"`
	}
	if err := s.fetchLootJSON(ctx, origin, "/api/v2/clients", nil, &discovery); err != nil {
		http.Error(w, err.Error(), http.StatusBadGateway)
		return
	}
	if discovery.Version != 2 || discovery.Clients == nil || len(discovery.Clients) > 16 {
		http.Error(w, "Airgetlam returned unsupported or incomplete client discovery.", http.StatusBadGateway)
		return
	}
	seen := make(map[string]bool, len(discovery.Clients))
	for _, client := range discovery.Clients {
		if client.ID == "" || seen[client.ID] {
			http.Error(w, "Airgetlam returned missing or duplicate client IDs.", http.StatusBadGateway)
			return
		}
		seen[client.ID] = true
	}
	var workers sync.WaitGroup
	for i := range discovery.Clients {
		workers.Add(1)
		go func() {
			defer workers.Done()
			client := &discovery.Clients[i]
			// Discovery is metadata only; never trust an embedded state or error.
			client.State, client.Error = nil, ""
			var state lootState
			query := url.Values{"topics": {"loot"}, "client": {client.ID}}
			if err := s.fetchLootJSON(ctx, origin, "/api/v2/state", query, &state); err != nil {
				client.Error = err.Error()
				return
			}
			if state.Version != 2 || state.ClientID != client.ID || state.GroundLoot == nil || state.ServerTime.IsZero() {
				client.Error = "Airgetlam returned an incomplete or mismatched loot snapshot."
				return
			}
			if !state.Active || state.Degraded || state.IdentityConflict || state.CaptureError != "" {
				state.GroundLoot = []json.RawMessage{}
			}
			client.State = &state
		}()
	}
	workers.Wait()
	writeJSON(w, http.StatusOK, discovery)
}
