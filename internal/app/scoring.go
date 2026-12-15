package app

import (
	"fmt"
	"math"
)

type GearReforgeLine struct {
	EffectID uint32
	Level    uint32
}

type GearPiece struct {
	Lines                   []GearReforgeLine
	LegacyDuplicateReforges bool
}

// Catalog IDs keep defaults independent of localized effect names.
var pairingDefaultEffectIDs = []uint32{
	7, 12, 3005, 2000104, 2302802, 2420104, 2420106, 3000301, 3046401,
	4000102, 4000105, 4100102, 4301102, 4301201, 4401103, 4401301,
	5003204, 5310406, 5310407,
}

func (p Preference) onlyScoreIfPaired(effectID uint32) bool {
	if p.OnlyScoreIfPaired != nil {
		return *p.OnlyScoreIfPaired
	}
	for _, id := range pairingDefaultEffectIDs {
		if id == effectID {
			return true
		}
	}
	return false
}

// ScoreGearPiece multiplies eligible line scores using normal (not limit-break) maxLevels.
// Duplicate lines are allowed only for legacy pieces.
func ScoreGearPiece(piece GearPiece, preferences map[uint32]Preference, maxLevels map[uint32]uint32) (float64, error) {
	if len(piece.Lines) == 0 {
		return 0, nil
	}

	score := 1.0
	hasImportantLine := false
	for _, line := range piece.Lines {
		preference := preferences[line.EffectID]
		if preference.Importance > 0 && line.Level > 0 && !preference.onlyScoreIfPaired(line.EffectID) &&
			(!preference.OnlyScoreAtMaxRank || line.Level >= maxLevels[line.EffectID]) {
			hasImportantLine = true
			break
		}
	}
	scoredLines := 0
	seen := make(map[uint32]struct{}, len(piece.Lines))
	for i, line := range piece.Lines {
		if line.EffectID == 0 {
			return 0, fmt.Errorf("reforge line %d has no effect ID", i+1)
		}
		if _, ok := seen[line.EffectID]; ok && !piece.LegacyDuplicateReforges {
			return 0, fmt.Errorf("reforge %d appears more than once on non-legacy gear", line.EffectID)
		}
		seen[line.EffectID] = struct{}{}
		maxLevel, ok := maxLevels[line.EffectID]
		if !ok || maxLevel == 0 {
			return 0, fmt.Errorf("reforge %d has no maximum level", line.EffectID)
		}
		preference := preferences[line.EffectID]
		if preference.Importance < 0 || preference.Importance > 5 {
			return 0, fmt.Errorf("reforge %d has invalid importance %d", line.EffectID, preference.Importance)
		}

		if preference.OnlyScoreAtMaxRank && line.Level < maxLevel ||
			preference.onlyScoreIfPaired(line.EffectID) && !hasImportantLine {
			continue
		}
		scoredLines++
		lineScore := float64(preference.Importance) * float64(line.Level) / float64(maxLevel)
		score *= lineScore
		if math.IsInf(score, 0) || math.IsNaN(score) {
			return 0, fmt.Errorf("gear score overflow at reforge line %d", i+1)
		}
	}
	if scoredLines == 0 {
		return 0, nil
	}
	return score, nil
}
