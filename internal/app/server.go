package app

import (
	"embed"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"log"
	"net/http"
	"net/url"
	"strings"
	"time"
)

const maxSettingsBody = 1 << 20
const maxCatalogBody = 32 << 20

//go:embed web/*
var webFiles embed.FS

type Server struct {
	settings *settingsStore
	client   *http.Client
	web      http.Handler
}

type ReforgeCatalog struct {
	Version   int                `json:"version"`
	Locale    string             `json:"locale"`
	Effects   []ReforgeEffect    `json:"effects"`
	Equipment []ReforgeEquipment `json:"equipment"`
	SlotViews []SlotView         `json:"slot_views,omitempty"`
}

type ReforgeEffect struct {
	ID             uint32   `json:"id"`
	Code           string   `json:"code"`
	Name           string   `json:"name"`
	Type           string   `json:"type"`
	BaseMaxLevel   uint32   `json:"base_max_level"`
	Equipment      []string `json:"equipment"`
	FeatureEnabled bool     `json:"feature_enabled"`
}

type ReforgeEquipment struct {
	Code           string `json:"code"`
	Name           string `json:"name"`
	FeatureEnabled bool   `json:"feature_enabled"`
}

func New(settingsPath string) (*Server, error) {
	settings, err := openSettings(settingsPath)
	if err != nil {
		return nil, err
	}
	webRoot, err := fs.Sub(webFiles, "web")
	if err != nil {
		return nil, fmt.Errorf("load web files: %w", err)
	}
	return &Server{
		settings: settings,
		client:   &http.Client{Timeout: 8 * time.Second},
		web:      http.FileServer(http.FS(webRoot)),
	}, nil
}

func (s *Server) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	switch r.URL.Path {
	case "/api/health":
		if requireMethod(w, r, http.MethodGet) {
			writeJSON(w, http.StatusOK, map[string]string{"status": "ok"})
		}
	case "/api/settings":
		s.serveSettings(w, r)
	case "/api/reforges":
		s.serveReforges(w, r)
	case "/api/loot":
		s.serveLoot(w, r)
	default:
		if strings.HasPrefix(r.URL.Path, "/api/") {
			http.NotFound(w, r)
			return
		}
		s.web.ServeHTTP(w, r)
	}
}

func (s *Server) serveSettings(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		writeJSON(w, http.StatusOK, s.settings.get())
	case http.MethodPut:
		r.Body = http.MaxBytesReader(w, r.Body, maxSettingsBody)
		decoder := json.NewDecoder(r.Body)
		decoder.DisallowUnknownFields()
		var settings Settings
		if err := decoder.Decode(&settings); err != nil {
			http.Error(w, "Invalid settings JSON: "+err.Error(), http.StatusBadRequest)
			return
		}
		if err := decoder.Decode(&struct{}{}); !errors.Is(err, io.EOF) {
			http.Error(w, "Settings body must contain one JSON object.", http.StatusBadRequest)
			return
		}
		if err := s.settings.put(settings); err != nil {
			http.Error(w, "Invalid settings: "+err.Error(), http.StatusBadRequest)
			return
		}
		writeJSON(w, http.StatusOK, s.settings.get())
	default:
		methodNotAllowed(w, http.MethodGet, http.MethodPut)
	}
}

func (s *Server) serveReforges(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	settings := s.settings.get()
	base, err := url.Parse(settings.AirgetlamURL)
	if err != nil {
		http.Error(w, "Saved Airgetlam URL is invalid.", http.StatusInternalServerError)
		return
	}
	base.Path = "/api/v2/catalog/reforges"
	request, err := http.NewRequestWithContext(r.Context(), http.MethodGet, base.String(), nil)
	if err != nil {
		http.Error(w, "Could not create Airgetlam request.", http.StatusInternalServerError)
		return
	}
	response, err := s.client.Do(request)
	if err != nil {
		http.Error(w, "Could not reach Airgetlam: "+err.Error(), http.StatusBadGateway)
		return
	}
	defer response.Body.Close()
	if response.StatusCode != http.StatusOK {
		http.Error(w, fmt.Sprintf("Airgetlam returned %s for the reforge catalog.", response.Status), http.StatusBadGateway)
		return
	}
	data, err := io.ReadAll(io.LimitReader(response.Body, maxCatalogBody+1))
	if err != nil {
		http.Error(w, "Could not read the Airgetlam catalog: "+err.Error(), http.StatusBadGateway)
		return
	}
	if len(data) > maxCatalogBody {
		http.Error(w, "Airgetlam catalog exceeds the response size limit.", http.StatusBadGateway)
		return
	}
	var rawCatalog map[string]json.RawMessage
	if err := json.Unmarshal(data, &rawCatalog); err != nil {
		http.Error(w, "Airgetlam returned invalid reforge catalog JSON.", http.StatusBadGateway)
		return
	}
	var catalog ReforgeCatalog
	if err := json.Unmarshal(data, &catalog); err != nil {
		http.Error(w, "Airgetlam returned invalid reforge catalog JSON.", http.StatusBadGateway)
		return
	}
	if catalog.Version != 1 || catalog.Effects == nil || catalog.Equipment == nil {
		http.Error(w, "Airgetlam returned an unsupported or incomplete reforge catalog.", http.StatusBadGateway)
		return
	}
	catalog.SlotViews = buildSlotViews(catalog)
	slotViews, err := json.Marshal(catalog.SlotViews)
	if err != nil {
		http.Error(w, "Could not group the Airgetlam reforge catalog.", http.StatusInternalServerError)
		return
	}
	rawCatalog["slot_views"] = slotViews
	pairingDefaults, err := json.Marshal(pairingDefaultEffectIDs)
	if err != nil {
		http.Error(w, "Could not encode reforge pairing defaults.", http.StatusInternalServerError)
		return
	}
	rawCatalog["pairing_default_effect_ids"] = pairingDefaults
	data, err = json.Marshal(rawCatalog)
	if err != nil {
		http.Error(w, "Could not encode the grouped reforge catalog.", http.StatusInternalServerError)
		return
	}
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(http.StatusOK)
	if _, err := w.Write(data); err != nil {
		log.Printf("write reforge catalog: %v", err)
	}
}

func requireMethod(w http.ResponseWriter, r *http.Request, method string) bool {
	if r.Method == method {
		return true
	}
	methodNotAllowed(w, method)
	return false
}

func methodNotAllowed(w http.ResponseWriter, methods ...string) {
	w.Header().Set("Allow", strings.Join(methods, ", "))
	http.Error(w, "Method not allowed.", http.StatusMethodNotAllowed)
}

func writeJSON(w http.ResponseWriter, status int, value any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	if err := json.NewEncoder(w).Encode(value); err != nil {
		log.Printf("write JSON response: %v", err)
	}
}
