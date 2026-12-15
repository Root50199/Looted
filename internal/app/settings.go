package app

import (
	"encoding/json"
	"errors"
	"fmt"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
)

const settingsVersion = 3

type Settings struct {
	Version        int                                         `json:"version"`
	AirgetlamURL   string                                      `json:"airgetlam_url"`
	Slots          []string                                    `json:"slots"`
	Preferences    map[string]map[string]map[uint32]Preference `json:"preferences"`
	IgnoredItemIDs []uint32                                    `json:"ignored_item_ids"`
	Highlights     HighlightSettings                           `json:"highlights"`
}

type Preference struct {
	Importance         int   `json:"importance"`
	OnlyScoreIfPaired  *bool `json:"only_score_if_paired,omitempty"`
	OnlyScoreAtMaxRank bool  `json:"only_score_at_max_rank"`
}

type HighlightSettings struct {
	Masterwork bool `json:"masterwork"`
	Figures    bool `json:"figures"`
}

func defaultSettings() Settings {
	return Settings{
		Version:      settingsVersion,
		AirgetlamURL: "http://127.0.0.1:8318",
		Slots: []string{
			"Head", "Body", "Hands", "Feet", "Main Hand", "Off-Hand", "Accessories",
		},
		Preferences:    make(map[string]map[string]map[uint32]Preference),
		IgnoredItemIDs: []uint32{},
		Highlights:     HighlightSettings{Masterwork: true, Figures: true},
	}
}

type settingsStore struct {
	mu       sync.RWMutex
	path     string
	settings Settings
}

func openSettings(path string) (*settingsStore, error) {
	settings := defaultSettings()
	data, err := os.ReadFile(path)
	switch {
	case errors.Is(err, os.ErrNotExist):
	case err != nil:
		return nil, fmt.Errorf("read settings: %w", err)
	default:
		if err := json.Unmarshal(data, &settings); err != nil {
			return nil, fmt.Errorf("decode settings: %w", err)
		}
		if settings.Version == 2 {
			settings.Version = settingsVersion
		} else if settings.Version != settingsVersion {
			return nil, fmt.Errorf("unsupported settings version %d", settings.Version)
		}
		if err := validateSettings(&settings); err != nil {
			return nil, fmt.Errorf("invalid saved settings: %w", err)
		}
	}
	return &settingsStore{path: path, settings: settings}, nil
}

func (s *settingsStore) get() Settings {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return cloneSettings(s.settings)
}

func (s *settingsStore) put(settings Settings) error {
	if err := validateSettings(&settings); err != nil {
		return err
	}
	settings.Version = settingsVersion
	data, err := json.MarshalIndent(settings, "", "  ")
	if err != nil {
		return fmt.Errorf("encode settings: %w", err)
	}

	s.mu.Lock()
	defer s.mu.Unlock()
	if err := os.MkdirAll(filepath.Dir(s.path), 0700); err != nil {
		return fmt.Errorf("create settings directory: %w", err)
	}
	temp, err := os.CreateTemp(filepath.Dir(s.path), ".settings-*.tmp")
	if err != nil {
		return fmt.Errorf("create temporary settings file: %w", err)
	}
	tempName := temp.Name()
	defer os.Remove(tempName)
	if err := temp.Chmod(0600); err != nil {
		temp.Close()
		return fmt.Errorf("secure temporary settings file: %w", err)
	}
	if _, err := temp.Write(data); err != nil {
		temp.Close()
		return fmt.Errorf("write settings: %w", err)
	}
	if err := temp.Sync(); err != nil {
		temp.Close()
		return fmt.Errorf("flush settings: %w", err)
	}
	if err := temp.Close(); err != nil {
		return fmt.Errorf("close temporary settings file: %w", err)
	}
	if err := os.Rename(tempName, s.path); err != nil {
		return fmt.Errorf("replace settings: %w", err)
	}
	s.settings = cloneSettings(settings)
	return nil
}

func validateSettings(settings *Settings) error {
	if settings.Version != 0 && settings.Version != settingsVersion {
		return fmt.Errorf("unsupported settings version %d", settings.Version)
	}
	base, err := url.Parse(strings.TrimSpace(settings.AirgetlamURL))
	if err != nil || (base.Scheme != "http" && base.Scheme != "https") || base.Host == "" ||
		base.User != nil || base.RawQuery != "" || base.Fragment != "" ||
		base.Path != "" && base.Path != "/" {
		return errors.New("airgetlam_url must be an HTTP(S) origin without credentials or a path")
	}
	settings.AirgetlamURL = strings.TrimRight(base.Scheme+"://"+base.Host, "/")

	if len(settings.Slots) == 0 || len(settings.Slots) > 64 {
		return errors.New("slots must contain between 1 and 64 names")
	}
	seen := make(map[string]bool, len(settings.Slots))
	for i, slot := range settings.Slots {
		slot = strings.TrimSpace(slot)
		key := strings.ToLower(slot)
		if slot == "" || len(slot) > 64 || seen[key] {
			return fmt.Errorf("slot %q is empty, too long, or duplicated", slot)
		}
		settings.Slots[i] = slot
		seen[key] = true
	}
	if settings.Preferences == nil {
		settings.Preferences = make(map[string]map[string]map[uint32]Preference)
	}
	if settings.IgnoredItemIDs == nil {
		settings.IgnoredItemIDs = []uint32{}
	}
	for slot, byList := range settings.Preferences {
		if !seen[strings.ToLower(slot)] {
			return fmt.Errorf("preferences refer to unknown slot %q", slot)
		}
		for listID, byEffect := range byList {
			if strings.TrimSpace(listID) == "" || len(byEffect) > 10000 {
				return fmt.Errorf("invalid reforge list %q in %q", listID, slot)
			}
			for effectID, preference := range byEffect {
				if effectID == 0 || preference.Importance < 0 || preference.Importance > 5 {
					return fmt.Errorf("invalid preference for reforge %d in %q/%q", effectID, slot, listID)
				}
			}
		}
	}
	sort.Slice(settings.IgnoredItemIDs, func(i, j int) bool {
		return settings.IgnoredItemIDs[i] < settings.IgnoredItemIDs[j]
	})
	for i, id := range settings.IgnoredItemIDs {
		if id == 0 || i > 0 && settings.IgnoredItemIDs[i-1] == id {
			return fmt.Errorf("ignored item IDs must be positive and unique")
		}
	}
	return nil
}

func cloneSettings(settings Settings) Settings {
	clone := settings
	clone.Slots = append([]string(nil), settings.Slots...)
	clone.IgnoredItemIDs = make([]uint32, len(settings.IgnoredItemIDs))
	copy(clone.IgnoredItemIDs, settings.IgnoredItemIDs)
	clone.Preferences = make(map[string]map[string]map[uint32]Preference, len(settings.Preferences))
	for slot, byList := range settings.Preferences {
		copyLists := make(map[string]map[uint32]Preference, len(byList))
		for listID, byEffect := range byList {
			copyEffects := make(map[uint32]Preference, len(byEffect))
			for id, preference := range byEffect {
				if preference.OnlyScoreIfPaired != nil {
					value := *preference.OnlyScoreIfPaired
					preference.OnlyScoreIfPaired = &value
				}
				copyEffects[id] = preference
			}
			copyLists[listID] = copyEffects
		}
		clone.Preferences[slot] = copyLists
	}
	return clone
}
