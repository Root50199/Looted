param(
    [Parameter(Mandatory = $true)][string]$ClientData,
    [string]$Output = (Join-Path $PSScriptRoot 'EquipmentVariants.csv')
)

$ErrorActionPreference = 'Stop'
$items = @{}
Get-ChildItem -LiteralPath (Join-Path $ClientData 'db') -Filter 'ItemDB*.xml' | Sort-Object Name | ForEach-Object {
    [xml]$table = Get-Content -LiteralPath $_.FullName -Raw
    foreach ($item in $table.SelectNodes('//Mabi_Item')) {
        $id = [uint32]$item.ID
        if ($item.Category -notlike '/equip/*' -or $item.Attr_RaceFilter -notmatch '^/(?:((?:human|elf|giant))/)?(male|female)/$') { continue }
        $race = $Matches[1]
        $gender = $Matches[2]
        $mesh = if ($gender -eq 'male') { $item.File_MaleMesh } else { $item.File_FemaleMesh }
        $mesh = $mesh -replace '^(?:female|male)_', ''
        $icon = $item.File_InvImage -replace '^([A-Z])(?:M|F)_', '$1_'
        $attributes = $item.Attributes | Where-Object { $_.Name -match '^Par_|^Attr_(Type|Grade|ActionFlag)$|^XML$' } |
            Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }
        $signature = if ($mesh -and $icon) { @($race, $item.Category, $mesh, $icon, $attributes) -join '|' }
        # Some variants use distinct worn meshes and icons, but share their dropped-item model.
        $fieldMesh = $item.File_FieldMesh -replace '^(?:female|male)_', ''
        $labelSuffix = if ($gender -eq 'male') { ' (?:for Men|\(M\))$' } else { ' (?:for Women|\(F\))$' }
        $familyLabel = if ($item.Text_Name0 -match $labelSuffix) { $item.Text_Name0 -replace $labelSuffix, '' }
        # The internal client label guards against a shared dropped model reused by unrelated items.
        $fieldSignature = if ($fieldMesh -and $familyLabel) {
            @($race, $item.Category, $fieldMesh, $familyLabel, $attributes) -join '|'
        }
        $items[$id] = [pscustomobject]@{
            Id = $id; Gender = $gender; Race = $race; Signature = $signature
            FieldSignature = $fieldSignature; Counterpart = 0
        }
    }
}
foreach ($signatureProperty in 'Signature', 'FieldSignature') {
    $items.Values | Where-Object { $_.$signatureProperty } | Group-Object $signatureProperty | ForEach-Object {
        $pair = $_.Group
        if ($pair.Count -eq 2 -and $pair[0].Gender -ne $pair[1].Gender -and
            $pair[0].Counterpart -eq 0 -and $pair[1].Counterpart -eq 0) {
            $pair[0].Counterpart = $pair[1].Id
            $pair[1].Counterpart = $pair[0].Id
        }
    }
}
$items.Values | Sort-Object Id | ForEach-Object { "$($_.Id),$($_.Gender),$($_.Counterpart),$($_.Race)" } |
    Set-Content -LiteralPath $Output -Encoding ascii
