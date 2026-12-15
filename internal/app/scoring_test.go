package app

import (
	"math"
	"testing"
)

func TestScoreGearPieceMultipliesLineScores(t *testing.T) {
	piece := GearPiece{
		Lines: []GearReforgeLine{
			{EffectID: 1, Level: 10},
			{EffectID: 2, Level: 5},
		},
	}
	preferences := map[uint32]Preference{
		1: {Importance: 3},
		2: {Importance: 4},
	}
	maxLevels := map[uint32]uint32{1: 20, 2: 10}

	got, err := ScoreGearPiece(piece, preferences, maxLevels)
	if err != nil {
		t.Fatal(err)
	}
	if got != 3 {
		t.Fatalf("gear score = %v, want 3", got)
	}
}

func TestScoreGearPieceMultipliesLegacyDuplicateLines(t *testing.T) {
	piece := GearPiece{
		Lines: []GearReforgeLine{
			{EffectID: 1, Level: 10},
			{EffectID: 1, Level: 20},
		},
		LegacyDuplicateReforges: true,
	}
	got, err := ScoreGearPiece(piece, map[uint32]Preference{1: {Importance: 4}}, map[uint32]uint32{1: 20})
	if err != nil {
		t.Fatal(err)
	}
	if got != 8 {
		t.Fatalf("gear score with duplicate legacy lines = %v, want 8", got)
	}
}

func TestScoreGearPieceRejectsNonLegacyDuplicateLines(t *testing.T) {
	piece := GearPiece{
		Lines: []GearReforgeLine{
			{EffectID: 1, Level: 10},
			{EffectID: 1, Level: 20},
		},
	}
	if _, err := ScoreGearPiece(piece, map[uint32]Preference{1: {Importance: 4}}, map[uint32]uint32{1: 20}); err == nil {
		t.Fatal("expected an error for duplicate reforges on non-legacy gear")
	}
}

func TestScoreGearPieceHandlesEmptyAndInvalidCatalogData(t *testing.T) {
	got, err := ScoreGearPiece(GearPiece{}, nil, nil)
	if err != nil || got != 0 {
		t.Fatalf("empty gear score = %v, %v; want 0, nil", got, err)
	}

	piece := GearPiece{Lines: []GearReforgeLine{{EffectID: 1, Level: 1}}}
	_, err = ScoreGearPiece(piece, nil, map[uint32]uint32{1: 0})
	if err == nil {
		t.Fatal("expected an error for a reforge with no maximum level")
	}
}

func TestScoreGearPieceReportsOverflow(t *testing.T) {
	lines := make([]GearReforgeLine, 1000)
	preferences := map[uint32]Preference{1: {Importance: 5}}
	maxLevels := map[uint32]uint32{1: 1}
	for i := range lines {
		lines[i] = GearReforgeLine{EffectID: 1, Level: math.MaxUint32}
	}

	piece := GearPiece{Lines: lines, LegacyDuplicateReforges: true}
	if _, err := ScoreGearPiece(piece, preferences, maxLevels); err == nil {
		t.Fatal("expected an error for an overflowing gear score")
	}
}

func TestScoreGearPieceConditionalLines(t *testing.T) {
	enabled, disabled := true, false
	tests := []struct {
		name        string
		lines       []GearReforgeLine
		preferences map[uint32]Preference
		legacy      bool
		want        float64
	}{
		{"protection alone", []GearReforgeLine{{12, 10}}, map[uint32]Preference{12: {Importance: 4}}, false, 0},
		{"mp alone", []GearReforgeLine{{7, 10}}, map[uint32]Preference{7: {Importance: 4}}, false, 0},
		{"conditional lines cannot qualify each other", []GearReforgeLine{{12, 10}, {7, 10}}, map[uint32]Preference{12: {Importance: 4}, 7: {Importance: 3}}, false, 0},
		{"important anchor", []GearReforgeLine{{12, 10}, {1, 5}}, map[uint32]Preference{12: {Importance: 4}, 1: {Importance: 3}}, false, 6},
		{"ignored line is not an anchor", []GearReforgeLine{{12, 10}, {1, 5}}, map[uint32]Preference{12: {Importance: 4}}, false, 0},
		{"zero level is not an anchor", []GearReforgeLine{{12, 10}, {1, 0}}, map[uint32]Preference{12: {Importance: 4}, 1: {Importance: 3}}, false, 0},
		{"explicitly unchecked default", []GearReforgeLine{{12, 10}}, map[uint32]Preference{12: {Importance: 4, OnlyScoreIfPaired: &disabled}}, false, 4},
		{"explicitly checked other effect", []GearReforgeLine{{1, 10}}, map[uint32]Preference{1: {Importance: 4, OnlyScoreIfPaired: &enabled}}, false, 0},
		{"legacy duplicates do not qualify each other", []GearReforgeLine{{12, 10}, {12, 5}}, map[uint32]Preference{12: {Importance: 4}}, true, 0},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got, err := ScoreGearPiece(GearPiece{Lines: tt.lines, LegacyDuplicateReforges: tt.legacy}, tt.preferences, map[uint32]uint32{1: 10, 7: 10, 12: 10})
			if err != nil || got != tt.want {
				t.Fatalf("score = %v, %v; want %v", got, err, tt.want)
			}
		})
	}
}

func TestScoreGearPieceMaxRankGate(t *testing.T) {
	tests := []struct {
		name        string
		lines       []GearReforgeLine
		preferences map[uint32]Preference
		want        float64
	}{
		{"below normal max", []GearReforgeLine{{1, 19}}, map[uint32]Preference{1: {Importance: 4, OnlyScoreAtMaxRank: true}}, 0},
		{"at normal max", []GearReforgeLine{{1, 20}}, map[uint32]Preference{1: {Importance: 4, OnlyScoreAtMaxRank: true}}, 4},
		{"above normal max also qualifies", []GearReforgeLine{{1, 21}}, map[uint32]Preference{1: {Importance: 4, OnlyScoreAtMaxRank: true}}, 4.2},
		{"unchecked keeps partial score", []GearReforgeLine{{1, 10}}, map[uint32]Preference{1: {Importance: 4}}, 2},
		{"excluded line does not zero another score", []GearReforgeLine{{1, 19}, {2, 20}}, map[uint32]Preference{1: {Importance: 4, OnlyScoreAtMaxRank: true}, 2: {Importance: 3}}, 3},
		{"excluded anchor cannot qualify protection", []GearReforgeLine{{1, 19}, {12, 20}}, map[uint32]Preference{1: {Importance: 4, OnlyScoreAtMaxRank: true}, 12: {Importance: 3}}, 0},
		{"max anchor qualifies protection", []GearReforgeLine{{1, 20}, {12, 20}}, map[uint32]Preference{1: {Importance: 4, OnlyScoreAtMaxRank: true}, 12: {Importance: 3}}, 12},
		{"both gates required", []GearReforgeLine{{1, 20}, {12, 19}}, map[uint32]Preference{1: {Importance: 4}, 12: {Importance: 3, OnlyScoreAtMaxRank: true}}, 4},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got, err := ScoreGearPiece(GearPiece{Lines: tt.lines}, tt.preferences, map[uint32]uint32{1: 20, 2: 20, 12: 20})
			if err != nil || math.Abs(got-tt.want) > 1e-12 {
				t.Fatalf("score = %v, %v; want %v", got, err, tt.want)
			}
		})
	}
}
