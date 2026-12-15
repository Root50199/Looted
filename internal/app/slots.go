package app

import (
	"sort"
	"strings"
)

type SlotView struct {
	ID            string           `json:"id"`
	Label         string           `json:"label"`
	SharedEffects []ReforgeEffect  `json:"shared_effects"`
	Sublists      []ReforgeSublist `json:"sublists"`
}

type ReforgeSublist struct {
	ID      string          `json:"id"`
	Label   string          `json:"label"`
	Codes   []string        `json:"codes"`
	Effects []ReforgeEffect `json:"effects"`
}

type equipmentGroupDefinition struct {
	code  string
	label string
}

var fixedEquipmentGroups = []struct {
	slot   string
	groups []equipmentGroupDefinition
}{
	{"Head", []equipmentGroupDefinition{{"Headgear", "Hat"}, {"Helm", "Heavy Helm"}}},
	{"Body", []equipmentGroupDefinition{
		{"ClothArmor", "Clothing"},
		{"ClothArmorComm", "Commerce Outfit"},
		{"Lightarmor", "Light Armor"},
		{"HeavyArmor", "Heavy Armor"},
	}},
	{"Hands", []equipmentGroupDefinition{{"Glove", "Gloves"}, {"Gauntlet", "Heavy Gauntlets"}}},
	{"Feet", []equipmentGroupDefinition{{"Shoes", "Shoes"}, {"Armorboots", "Heavy Greaves"}}},
	{"Off-Hand", []equipmentGroupDefinition{{"Shield", "Shield"}, {"Orb", "Orb"}}},
	{"Accessories", []equipmentGroupDefinition{{"Accessary", "Accessories"}}},
}

func buildSlotViews(catalog ReforgeCatalog) []SlotView {
	equipment := make(map[string]ReforgeEquipment, len(catalog.Equipment))
	for _, entry := range catalog.Equipment {
		if entry.Code != "" && entry.FeatureEnabled {
			equipment[entry.Code] = entry
		}
	}

	used := make(map[string]bool)
	views := make([]SlotView, 0, 7)
	for _, definition := range fixedEquipmentGroups {
		groups := make([]ReforgeSublist, 0, len(definition.groups))
		for _, group := range definition.groups {
			entry, ok := equipment[group.code]
			if !ok {
				continue
			}
			used[group.code] = true
			label := group.label
			if entry.Name != "" && group.code != "ClothArmorComm" {
				label = entry.Name
			}
			groups = append(groups, ReforgeSublist{
				ID:    equipmentGroupID([]string{group.code}),
				Label: label,
				Codes: []string{group.code},
			})
		}
		if len(groups) > 0 {
			views = append(views, makeSlotView(definition.slot, groups, catalog.Effects))
		}
	}

	mainHandNames := make(map[string][]string)
	for code, entry := range equipment {
		if used[code] {
			continue
		}
		name := entry.Name
		if name == "" {
			name = code
		}
		mainHandNames[name] = append(mainHandNames[name], code)
	}
	names := make([]string, 0, len(mainHandNames))
	for name := range mainHandNames {
		names = append(names, name)
	}
	sort.Slice(names, func(i, j int) bool {
		return strings.ToLower(names[i]) < strings.ToLower(names[j])
	})
	mainHandGroups := make([]ReforgeSublist, 0, len(names))
	for _, name := range names {
		codes := mainHandNames[name]
		sort.Strings(codes)
		mainHandGroups = append(mainHandGroups, ReforgeSublist{
			ID:    equipmentGroupID(codes),
			Label: name,
			Codes: codes,
		})
	}
	if len(mainHandGroups) > 0 {
		views = append(views, makeSlotView("Main Hand", mainHandGroups, catalog.Effects))
	}
	return views
}

func makeSlotView(slot string, groups []ReforgeSublist, effects []ReforgeEffect) SlotView {
	view := SlotView{ID: slot, Label: slot, SharedEffects: []ReforgeEffect{}, Sublists: groups}
	if len(groups) == 1 {
		groups[0].Effects = eligibleEffects(effects, groups[0].Codes)
		view.Sublists[0] = groups[0]
		return view
	}

	shared := make(map[uint32]bool)
	for _, effect := range effects {
		if !effect.FeatureEnabled {
			continue
		}
		appliesEverywhere := true
		for _, group := range groups {
			if !effectAppliesTo(effect, group.Codes) {
				appliesEverywhere = false
				break
			}
		}
		if appliesEverywhere {
			shared[effect.ID] = true
			view.SharedEffects = append(view.SharedEffects, effect)
		}
	}
	for i := range view.Sublists {
		view.Sublists[i].Effects = eligibleEffects(effects, view.Sublists[i].Codes)
		unique := view.Sublists[i].Effects[:0]
		for _, effect := range view.Sublists[i].Effects {
			if !shared[effect.ID] {
				unique = append(unique, effect)
			}
		}
		view.Sublists[i].Effects = unique
	}
	return view
}

func eligibleEffects(effects []ReforgeEffect, codes []string) []ReforgeEffect {
	eligible := make([]ReforgeEffect, 0)
	for _, effect := range effects {
		if effect.FeatureEnabled && effectAppliesTo(effect, codes) {
			eligible = append(eligible, effect)
		}
	}
	return eligible
}

func effectAppliesTo(effect ReforgeEffect, codes []string) bool {
	if len(effect.Equipment) == 0 {
		return true
	}
	allowed := make(map[string]bool, len(effect.Equipment))
	for _, code := range effect.Equipment {
		allowed[code] = true
	}
	for _, code := range codes {
		if allowed[code] {
			return true
		}
	}
	return false
}

func equipmentGroupID(codes []string) string {
	sorted := append([]string(nil), codes...)
	sort.Strings(sorted)
	return "equipment:" + strings.Join(sorted, "+")
}
