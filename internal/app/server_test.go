package app

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestSettingsRoundTripPersistsPreferencesAndIgnores(t *testing.T) {
	path := filepath.Join(t.TempDir(), "data", "settings.json")
	server, err := New(path)
	if err != nil {
		t.Fatal(err)
	}

	get := httptest.NewRecorder()
	server.ServeHTTP(get, httptest.NewRequest(http.MethodGet, "/api/settings", nil))
	var settings Settings
	if err := json.Unmarshal(get.Body.Bytes(), &settings); err != nil {
		t.Fatal(err)
	}
	if get.Code != http.StatusOK || len(settings.Slots) == 0 || settings.AirgetlamURL == "" ||
		settings.IgnoredItemIDs == nil {
		t.Fatalf("unexpected defaults: status=%d settings=%+v", get.Code, settings)
	}
	wantSlots := []string{
		"Head", "Body", "Hands", "Feet", "Main Hand", "Off-Hand", "Accessories",
	}
	if len(settings.Slots) != len(wantSlots) {
		t.Fatalf("got %d default slots, want %d: %v", len(settings.Slots), len(wantSlots), settings.Slots)
	}
	for i, slot := range wantSlots {
		if settings.Slots[i] != slot {
			t.Errorf("default slot %d = %q, want %q", i, settings.Slots[i], slot)
		}
	}
	enabled, disabled := true, false
	settings.Preferences["Head"] = map[string]map[uint32]Preference{
		"shared": {12001: {Importance: 5, OnlyScoreIfPaired: &enabled, OnlyScoreAtMaxRank: true}, 12: {Importance: 3, OnlyScoreIfPaired: &disabled}},
	}
	settings.Preferences["Body"] = map[string]map[uint32]Preference{
		"equipment:ClothArmorComm": {12001: {Importance: 2}},
	}
	settings.IgnoredItemIDs = []uint32{1002, 1001}

	body, err := json.Marshal(settings)
	if err != nil {
		t.Fatal(err)
	}
	put := httptest.NewRecorder()
	server.ServeHTTP(put, httptest.NewRequest(http.MethodPut, "/api/settings", strings.NewReader(string(body))))
	if put.Code != http.StatusOK {
		t.Fatalf("PUT /api/settings returned %d: %s", put.Code, put.Body)
	}
	settings.Highlights.Figures = false
	body, err = json.Marshal(settings)
	if err != nil {
		t.Fatal(err)
	}
	secondPut := httptest.NewRecorder()
	server.ServeHTTP(secondPut, httptest.NewRequest(http.MethodPut, "/api/settings", strings.NewReader(string(body))))
	if secondPut.Code != http.StatusOK {
		t.Fatalf("second PUT /api/settings returned %d: %s", secondPut.Code, secondPut.Body)
	}
	if _, err := os.Stat(path); err != nil {
		t.Fatalf("settings were not persisted: %v", err)
	}

	reopened, err := New(path)
	if err != nil {
		t.Fatal(err)
	}
	got := reopened.settings.get()
	if !got.Preferences["Head"]["shared"][12001].onlyScoreIfPaired(12001) ||
		got.Preferences["Head"]["shared"][12].onlyScoreIfPaired(12) {
		t.Fatal("explicit pairing overrides did not round-trip")
	}
	*got.Preferences["Head"]["shared"][12001].OnlyScoreIfPaired = false
	if !reopened.settings.get().Preferences["Head"]["shared"][12001].onlyScoreIfPaired(12001) {
		t.Fatal("editing returned settings mutated the stored pairing preference")
	}
	if got.Preferences["Head"]["shared"][12001].Importance != 5 ||
		!got.Preferences["Head"]["shared"][12001].OnlyScoreAtMaxRank ||
		got.Preferences["Body"]["equipment:ClothArmorComm"][12001].OnlyScoreAtMaxRank ||
		got.Preferences["Body"]["equipment:ClothArmorComm"][12001].Importance != 2 ||
		got.IgnoredItemIDs[0] != 1001 || got.Highlights.Figures {
		t.Fatalf("settings did not round-trip: %+v", got)
	}
}

func TestSettingsRejectInvalidDataWithoutReplacingSavedValue(t *testing.T) {
	server, err := New(filepath.Join(t.TempDir(), "settings.json"))
	if err != nil {
		t.Fatal(err)
	}
	before := server.settings.get()
	for _, body := range []string{
		`{"version":3,"airgetlam_url":"file:///tmp/x","slots":["Head"],"preferences":{},"ignored_item_ids":[],"highlights":{}}`,
		`{"version":3,"airgetlam_url":"http://127.0.0.1:8318","slots":["Head"],"preferences":{"Head":{"shared":{"1":{"importance":6}}}},"ignored_item_ids":[],"highlights":{}}`,
		`{"version":3,"airgetlam_url":"http://127.0.0.1:8318","slots":["Head","head"],"preferences":{},"ignored_item_ids":[],"highlights":{}}`,
	} {
		response := httptest.NewRecorder()
		server.ServeHTTP(response, httptest.NewRequest(http.MethodPut, "/api/settings", strings.NewReader(body)))
		if response.Code != http.StatusBadRequest {
			t.Errorf("invalid settings returned %d, want 400: %s", response.Code, body)
		}
	}
	if got := server.settings.get(); got.AirgetlamURL != before.AirgetlamURL {
		t.Fatalf("invalid update changed settings: before=%+v after=%+v", before, got)
	}
}

func TestSettingsVersionTwoDropsMultiplierSequences(t *testing.T) {
	path := filepath.Join(t.TempDir(), "settings.json")
	legacy := `{"version":2,"airgetlam_url":"http://127.0.0.1:8318","slots":["Head"],"preferences":{"Head":{"shared":{"12001":{"importance":4,"multipliers":[1,1.5]}}}},"ignored_item_ids":[],"highlights":{}}`
	if err := os.WriteFile(path, []byte(legacy), 0600); err != nil {
		t.Fatal(err)
	}

	store, err := openSettings(path)
	if err != nil {
		t.Fatal(err)
	}
	settings := store.get()
	if settings.Version != settingsVersion || settings.Preferences["Head"]["shared"][12001].Importance != 4 {
		t.Fatalf("version 2 settings were not migrated: %+v", settings)
	}
	if err := store.put(settings); err != nil {
		t.Fatal(err)
	}
	data, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(string(data), "multipliers") {
		t.Fatalf("obsolete multipliers were persisted: %s", data)
	}
}

func TestReforgeCatalogProxy(t *testing.T) {
	upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/api/v2/catalog/reforges" {
			t.Errorf("unexpected upstream path %q", r.URL.Path)
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"version":1,"locale":"usa","effects":[{"id":10,"code":"Test","name":"Test Reforge","equipment":["Headgear"],"feature_enabled":true}],"equipment":[{"code":"Headgear","name":"Hat","feature_enabled":true}],"future_field":"preserved"}`))
	}))
	defer upstream.Close()

	server, err := New(filepath.Join(t.TempDir(), "settings.json"))
	if err != nil {
		t.Fatal(err)
	}
	settings := server.settings.get()
	settings.AirgetlamURL = upstream.URL
	if err := server.settings.put(settings); err != nil {
		t.Fatal(err)
	}
	response := httptest.NewRecorder()
	server.ServeHTTP(response, httptest.NewRequest(http.MethodGet, "/api/reforges", nil))
	if response.Code != http.StatusOK || !strings.Contains(response.Body.String(), `"id":10`) ||
		!strings.Contains(response.Body.String(), `"slot_views"`) ||
		!strings.Contains(response.Body.String(), `"future_field":"preserved"`) {
		t.Fatalf("catalog proxy returned %d: %s", response.Code, response.Body)
	}
}

func TestSlotViewsSeparateSharedAndEquipmentSpecificReforges(t *testing.T) {
	catalog := ReforgeCatalog{
		Equipment: []ReforgeEquipment{
			{Code: "Headgear", Name: "Hat", FeatureEnabled: true},
			{Code: "Helm", Name: "Heavy Helm", FeatureEnabled: true},
			{Code: "ClothArmor", Name: "Clothing", FeatureEnabled: true},
			{Code: "ClothArmorComm", Name: "Clothing", FeatureEnabled: true},
			{Code: "Lightarmor", Name: "Light Armor", FeatureEnabled: true},
			{Code: "HeavyArmor", Name: "Heavy Armor", FeatureEnabled: true},
		},
		Effects: []ReforgeEffect{
			{ID: 1, Name: "Shared head reforge", Equipment: []string{"Headgear", "Helm"}, FeatureEnabled: true},
			{ID: 2, Name: "Hat reforge", Equipment: []string{"Headgear"}, FeatureEnabled: true},
			{ID: 3, Name: "Universal reforge", FeatureEnabled: true},
			{ID: 4, Name: "Shared armor reforge", Equipment: []string{"ClothArmor", "ClothArmorComm", "Lightarmor", "HeavyArmor"}, BaseMaxLevel: 20, FeatureEnabled: true},
			{ID: 5, Name: "Commerce outfit speed", Equipment: []string{"ClothArmorComm"}, BaseMaxLevel: 30, FeatureEnabled: true},
			{ID: 6, Name: "Disabled commerce reforge", Equipment: []string{"ClothArmorComm"}, FeatureEnabled: false},
		},
	}
	views := buildSlotViews(catalog)
	head := slotViewByID(t, views, "Head")
	if got := effectIDs(head.SharedEffects); !equalIDs(got, []uint32{1, 3}) {
		t.Fatalf("shared head reforges = %v, want [1 3]", got)
	}
	hat := sublistByCode(t, head.Sublists, "Headgear")
	if got := effectIDs(hat.Effects); !equalIDs(got, []uint32{2}) {
		t.Fatalf("hat-only reforges = %v, want [2]", got)
	}

	body := slotViewByID(t, views, "Body")
	if got := effectIDs(body.SharedEffects); !equalIDs(got, []uint32{3, 4}) {
		t.Fatalf("shared body reforges = %v, want [3 4]", got)
	}
	commerce := sublistByCode(t, body.Sublists, "ClothArmorComm")
	if got := effectIDs(commerce.Effects); !equalIDs(got, []uint32{5}) {
		t.Fatalf("commerce-only reforges = %v, want [5]", got)
	}
	if commerce.Effects[0].BaseMaxLevel != 30 {
		t.Fatalf("commerce reforge maximum level = %d, want 30", commerce.Effects[0].BaseMaxLevel)
	}
}

func slotViewByID(t *testing.T, views []SlotView, id string) SlotView {
	t.Helper()
	for _, view := range views {
		if view.ID == id {
			return view
		}
	}
	t.Fatalf("slot view %q not found", id)
	return SlotView{}
}

func sublistByCode(t *testing.T, lists []ReforgeSublist, code string) ReforgeSublist {
	t.Helper()
	for _, list := range lists {
		for _, candidate := range list.Codes {
			if candidate == code {
				return list
			}
		}
	}
	t.Fatalf("sublist for equipment code %q not found", code)
	return ReforgeSublist{}
}

func effectIDs(effects []ReforgeEffect) []uint32 {
	ids := make([]uint32, len(effects))
	for i, effect := range effects {
		ids[i] = effect.ID
	}
	return ids
}

func equalIDs(left, right []uint32) bool {
	if len(left) != len(right) {
		return false
	}
	for i := range left {
		if left[i] != right[i] {
			return false
		}
	}
	return true
}

func TestReforgeCatalogProxyReportsUpstreamErrors(t *testing.T) {
	upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		http.Error(w, "catalog unavailable", http.StatusServiceUnavailable)
	}))
	defer upstream.Close()

	server, err := New(filepath.Join(t.TempDir(), "settings.json"))
	if err != nil {
		t.Fatal(err)
	}
	settings := server.settings.get()
	settings.AirgetlamURL = upstream.URL
	if err := server.settings.put(settings); err != nil {
		t.Fatal(err)
	}
	response := httptest.NewRecorder()
	server.ServeHTTP(response, httptest.NewRequest(http.MethodGet, "/api/reforges", nil))
	if response.Code != http.StatusBadGateway {
		t.Fatalf("upstream failure returned %d, want 502: %s", response.Code, response.Body)
	}
}
