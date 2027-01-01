# Checks that the matrices, the configurations, the modules, README.md, PROMISES.md and the run record say the
# same thing. It reads text only, so it needs neither Java nor the toolchain, and it runs under PowerShell 7 on
# any host. Every finding is printed, and the exit code is 1 when there is one.
param(
    [string]$PromisesPath = (Join-Path $PSScriptRoot "PROMISES.md"),
    [switch]$SkipRecord
)

$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "Matrix-Record.ps1")

$findings = [System.Collections.Generic.List[string]]::new()

function Add-Finding {
    param([string]$Check, [string]$Text)

    $findings.Add("[$Check] $Text")
}

# TLA+ names, file names and digests differ by case, and the collections of PowerShell's own literals do not
# tell case apart, so every set and every lookup here is ordinal.
function New-NameSet {
    param([string[]]$Names = @())

    $set = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $Names) {
        [void]$set.Add($name)
    }

    return , $set
}

function Get-FileNameSet {
    param([string]$Pattern)

    return , (New-NameSet @([IO.Directory]::GetFiles($PSScriptRoot, $Pattern) | ForEach-Object { [IO.Path]::GetFileName($_) }))
}

$sectionOfKeyword = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
foreach ($keyword in "SPECIFICATION", "INIT", "NEXT", "SYMMETRY", "VIEW", "CHECK_DEADLOCK", "ALIAS", "POSTCONDITION") {
    $sectionOfKeyword[$keyword] = $keyword
}

foreach ($keyword in "CONSTANT", "INVARIANT", "CONSTRAINT", "ACTION_CONSTRAINT") {
    $sectionOfKeyword[$keyword] = $keyword
    $sectionOfKeyword["${keyword}S"] = $keyword
}

$sectionOfKeyword["PROPERTY"] = "PROPERTY"
$sectionOfKeyword["PROPERTIES"] = "PROPERTY"

# A section runs from its keyword to the next one, and its names stand on the keyword's line or on later ones,
# so the text is read as words rather than as lines.
function Read-Configuration {
    param([string]$Name)

    $names = @{
        INVARIANT = [System.Collections.Generic.List[string]]::new()
        PROPERTY  = [System.Collections.Generic.List[string]]::new()
    }

    $section = ""
    $code = Remove-TlaComment ([IO.File]::ReadAllText((Join-Path $PSScriptRoot $Name)))
    foreach ($word in $code -split "\s+" | Where-Object { $_ }) {
        if ($sectionOfKeyword.ContainsKey($word)) {
            $section = $sectionOfKeyword[$word]
        }
        elseif (-not $section) {
            Add-Finding "A" "${Name}: '$word' stands before any section keyword."
        }
        elseif ($section -in "INVARIANT", "PROPERTY") {
            if ($word -cnotmatch "^[A-Za-z0-9_]+$") {
                Add-Finding "A" "${Name}: '$word' under $section is not a name."
            }
            elseif ($names[$section].Contains($word)) {
                Add-Finding "A" "${Name}: $word is listed twice under $section."
            }
            else {
                $names[$section].Add($word)
            }
        }
    }

    return [PSCustomObject]@{
        Invariants = $names["INVARIANT"].ToArray()
        Properties = $names["PROPERTY"].ToArray()
    }
}

$configurationFiles = Get-FileNameSet "*.cfg"
$moduleFiles = Get-FileNameSet "*.tla"
$matrixFiles = Get-FileNameSet "*.matrix"
$scriptFiles = Get-FileNameSet "Run-*.*"
$matrixNames = @($matrixFiles | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object)

# Check A: the matrices and the directory hold the same configurations and the same modules.
if ($matrixNames.Count -eq 0) {
    Add-Finding "A" "The directory holds no matrix, so nothing pins its configurations."
}

$configurations = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
foreach ($name in $configurationFiles | Sort-Object) {
    $configurations[$name] = Read-Configuration $name
}

$moduleCode = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
foreach ($name in $moduleFiles) {
    $moduleCode[$name] = Remove-TlaComment ([IO.File]::ReadAllText((Join-Path $PSScriptRoot $name)))
}

$rows = [System.Collections.Generic.List[object]]::new()
$placeOfConfiguration = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
$closures = [System.Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::Ordinal)
foreach ($matrix in $matrixNames) {
    $number = 0
    foreach ($line in [IO.File]::ReadAllLines((Join-Path $PSScriptRoot "$matrix.matrix"))) {
        $number++
        if (-not $line.Trim() -or $line.TrimStart().StartsWith("#")) {
            continue
        }

        $place = "$matrix.matrix line $number"
        $fields = $line -split "`t"
        if ($fields.Count -lt 3 -or $fields.Count -gt 4) {
            Add-Finding "A" "${place}: the row has $($fields.Count) tab-separated fields, and a row has three or four."
            continue
        }

        $row = [PSCustomObject]@{
            Matrix        = $matrix
            Configuration = $fields[0]
            Name          = $fields[0] -creplace "\.cfg$", ""
            Specification = $fields[1]
            Expected      = $fields[2]
            Breaks        = if ($fields.Count -eq 4) { $fields[3] } else { "" }
            Checks        = $null
        }

        $rows.Add($row)

        if ($placeOfConfiguration.ContainsKey($row.Configuration)) {
            Add-Finding "A" "${place}: $($row.Configuration) is already named at $($placeOfConfiguration[$row.Configuration])."
        }
        else {
            $placeOfConfiguration[$row.Configuration] = $place
        }

        if ($configurations.ContainsKey($row.Configuration)) {
            $row.Checks = $configurations[$row.Configuration]
        }
        else {
            Add-Finding "A" "${place}: the configuration $($row.Configuration) does not exist."
        }

        $specificationExists = $moduleFiles.Contains($row.Specification)
        if (-not $specificationExists) {
            Add-Finding "A" "${place}: the specification $($row.Specification) does not exist."
        }
        elseif (-not $closures.ContainsKey($row.Specification)) {
            $closures[$row.Specification] = @(Get-LocalModuleClosure $PSScriptRoot $row.Specification)
        }

        if ($row.Expected -cnotin "green", "red") {
            Add-Finding "A" "${place}: the expected outcome of $($row.Configuration) is '$($row.Expected)', and it has to be green or red."
        }

        if ($row.Breaks) {
            if ($row.Expected -cne "red") {
                Add-Finding "A" "${place}: $($row.Configuration) is not red and names $($row.Breaks) as the invariant it breaks."
            }

            if ($specificationExists) {
                $definition = "(?m)^$([regex]::Escape($row.Breaks))[ \t]*=="
                $defining = @($closures[$row.Specification] | Where-Object { $moduleCode[$_] -cmatch $definition })
                if ($defining.Count -eq 0) {
                    Add-Finding "A" "${place}: $($row.Breaks) is defined neither in $($row.Specification) nor in a local module it reaches."
                }
            }

            if ($row.Checks -and $row.Checks.Invariants -cnotcontains $row.Breaks) {
                Add-Finding "A" "${place}: $($row.Configuration) does not list $($row.Breaks) under INVARIANTS."
            }
        }
        elseif ($row.Expected -ceq "red" -and $row.Checks) {
            # TLC does not name the temporal property it finds violated, so such a row says what broke only when
            # its configuration checks one property and nothing else.
            if ($row.Checks.Properties.Count -ne 1 -or $row.Checks.Invariants.Count -ne 0) {
                Add-Finding "A" "${place}: $($row.Configuration) is red and the row names no invariant, so the configuration has to list exactly one property and no invariant. It lists $($row.Checks.Properties.Count) under PROPERTIES and $($row.Checks.Invariants.Count) under INVARIANTS."
            }
        }
    }
}

foreach ($name in $configurationFiles | Sort-Object) {
    if (-not $placeOfConfiguration.ContainsKey($name)) {
        Add-Finding "A" "$name is named by no matrix row."
    }
}

$reachedModules = New-NameSet @($closures.Values | ForEach-Object { $_ })
foreach ($name in $moduleFiles | Sort-Object) {
    if (-not $reachedModules.Contains($name)) {
        Add-Finding "A" "$name is no row's specification and no such specification reaches it."
    }
}

# Check B: PROMISES.md states what the rows establish, no more and no less. The derivation takes a name from
# the green rows, because a name only red rows list is a witness or a defect rather than something that holds.
function Get-DerivedPromise {
    param([object[]]$SpecificationRows)

    $promises = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $green = @($SpecificationRows | Where-Object { $_.Expected -ceq "green" -and $_.Checks })
    $red = @($SpecificationRows | Where-Object { $_.Expected -ceq "red" -and $_.Checks })
    foreach ($kind in "invariant", "property") {
        $list = if ($kind -eq "invariant") { "Invariants" } else { "Properties" }
        foreach ($name in $green | ForEach-Object { $_.Checks.$list } | Sort-Object -Unique -CaseSensitive) {
            if ($promises.ContainsKey($name)) {
                Add-Finding "B" "$($SpecificationRows[0].Specification): green rows list $name both as an invariant and as a property."
                continue
            }

            $broken = if ($kind -eq "invariant") {
                @($red | Where-Object { $_.Breaks -ceq $name })
            }
            else {
                @($red | Where-Object { -not $_.Breaks -and $_.Checks.Properties -ccontains $name })
            }

            $promises[$name] = [PSCustomObject]@{
                Name   = $name
                Kind   = $kind
                Holds  = @($green | Where-Object { $_.Checks.$list -ccontains $name } | ForEach-Object Name)
                Broken = @($broken | ForEach-Object Name)
            }
        }
    }

    return , $promises
}

# The witnesses of a specification, as pairs of a name and a row. A red row that breaks a name no green row
# lists as an invariant shows a state to be reachable, so the named statement is false of the model on purpose.
function Get-DerivedWitness {
    param([object[]]$SpecificationRows)

    $held = New-NameSet @($SpecificationRows | Where-Object { $_.Expected -ceq "green" -and $_.Checks } | ForEach-Object { $_.Checks.Invariants })
    $witnesses = $SpecificationRows | Where-Object { $_.Expected -ceq "red" -and $_.Breaks -and -not $held.Contains($_.Breaks) }

    return , (New-NameSet @($witnesses | ForEach-Object { "$($_.Breaks) at $($_.Name)" }))
}

# One cell of configuration names. An entry that is not a single name in backticks is reported and left out.
function Read-NameList {
    param([string]$Cell, [string]$Place, [string]$Column)

    $names = New-NameSet
    foreach ($entry in $Cell -split "," | ForEach-Object Trim) {
        if ($entry -cnotmatch '^`([A-Za-z0-9_]+)`$') {
            Add-Finding "B" "${Place}: '$entry' under '$Column' is not one configuration name in backticks without its extension."
        }
        elseif (-not $names.Add($Matches[1])) {
            Add-Finding "B" "${Place}: $($Matches[1]) stands twice under '$Column'."
        }
    }

    return , $names
}

function Compare-NameList {
    param([string[]]$Derived, [System.Collections.Generic.HashSet[string]]$Stated, [string]$Place, [string]$Column)

    $derivedSet = New-NameSet $Derived
    foreach ($name in $Derived | Where-Object { -not $Stated.Contains($_) }) {
        Add-Finding "B" "${Place}: $name is missing under '$Column'."
    }

    foreach ($name in $Stated | Where-Object { -not $derivedSet.Contains($_) } | Sort-Object) {
        Add-Finding "B" "${Place}: $name stands under '$Column' and the matrices do not put it there."
    }
}

function Test-PromiseSection {
    param([string]$Module, [string[]]$Lines, [System.Collections.Generic.Dictionary[string, object]]$Derived)

    $header = "| Promise | Kind | Says | Holds at | Broken at |"
    $unpairedOpening = "Checked without a negative pair:"
    $place = "PROMISES.md, $Module"
    $tabled = New-NameSet
    $unpaired = New-NameSet
    $tables = 0
    $unpairedLines = 0

    for ($index = 0; $index -lt $Lines.Count; $index++) {
        $line = $Lines[$index].Trim()
        if ($line.StartsWith($unpairedOpening, [StringComparison]::Ordinal)) {
            $unpairedLines++
            if ($unpairedLines -gt 1) {
                Add-Finding "B" "${place}: the section has more than one line '$unpairedOpening'."
            }

            if ($line -cnotmatch '^Checked without a negative pair: `[A-Za-z0-9_]+`(, `[A-Za-z0-9_]+`)*\.$') {
                Add-Finding "B" "${place}: the line '$unpairedOpening' has to be one line of names in backticks, separated by commas and closed by a full stop."
            }

            foreach ($match in [regex]::Matches($line, '`([^`]*)`')) {
                $name = $match.Groups[1].Value
                if (-not $unpaired.Add($name)) {
                    Add-Finding "B" "${place}: $name stands twice in the line '$unpairedOpening'."
                }
            }

            continue
        }

        if (-not $line.StartsWith("|")) {
            continue
        }

        $tables++
        if ($tables -gt 1) {
            Add-Finding "B" "${place}: the section has more than one table."
        }

        if ($line -cne $header) {
            Add-Finding "B" "${place}: a table opens with '$line', and its header has to be '$header'."
            while ($index + 1 -lt $Lines.Count -and $Lines[$index + 1].Trim().StartsWith("|")) {
                $index++
            }

            continue
        }

        if ($index + 1 -lt $Lines.Count -and $Lines[$index + 1].Trim() -match "^\|(\s*:?-+:?\s*\|){5}$") {
            $index++
        }
        else {
            Add-Finding "B" "${place}: the table header is not followed by a separator line of five columns."
        }

        while ($index + 1 -lt $Lines.Count -and $Lines[$index + 1].Trim().StartsWith("|")) {
            $index++
            $text = $Lines[$index].Trim()

            # A pipe inside a cell is written as \| in Markdown, so only an unescaped one ends a cell.
            $cells = @(($text -replace "^\|", "" -replace "(?<!\\)\|$", "") -split "(?<!\\)\|" | ForEach-Object Trim)
            if ($cells.Count -ne 5) {
                Add-Finding "B" "${place}: the table row '$text' has $($cells.Count) cells, and a row has five."
                continue
            }

            if ($cells[0] -cnotmatch '^`([A-Za-z0-9_]+)`$') {
                Add-Finding "B" "${place}: '$($cells[0])' under 'Promise' is not one name in backticks."
                continue
            }

            $name = $Matches[1]
            $rowPlace = "$place, $name"
            if (-not $tabled.Add($name)) {
                Add-Finding "B" "${rowPlace}: the promise has more than one table row."
            }

            if (-not $cells[2]) {
                Add-Finding "B" "${rowPlace}: the cell under 'Says' is empty."
            }

            if (-not $Derived.ContainsKey($name)) {
                Add-Finding "B" "${rowPlace}: no green row of $Module.tla lists the name."
                continue
            }

            $promise = $Derived[$name]
            if ($cells[1] -cne $promise.Kind) {
                Add-Finding "B" "${rowPlace}: the kind is '$($cells[1])', and the configurations list it as $($promise.Kind)."
            }

            if ($promise.Broken.Count -eq 0) {
                Add-Finding "B" "${rowPlace}: no red row breaks the name, so it belongs in the line '$unpairedOpening' and not in the table."
                continue
            }

            Compare-NameList $promise.Holds (Read-NameList $cells[3] $rowPlace "Holds at") $rowPlace "Holds at"
            Compare-NameList $promise.Broken (Read-NameList $cells[4] $rowPlace "Broken at") $rowPlace "Broken at"
        }
    }

    foreach ($promise in $Derived.Values) {
        if ($promise.Broken.Count -gt 0) {
            if (-not $tabled.Contains($promise.Name)) {
                Add-Finding "B" "${place}, $($promise.Name): the $($promise.Kind) has no table row. It holds at $($promise.Holds -join ', ') and is broken at $($promise.Broken -join ', ')."
            }

            if ($unpaired.Contains($promise.Name)) {
                Add-Finding "B" "${place}, $($promise.Name): the name stands in the line '$unpairedOpening', and it is broken at $($promise.Broken -join ', ')."
            }
        }
        elseif (-not $unpaired.Contains($promise.Name)) {
            Add-Finding "B" "${place}, $($promise.Name): no red row breaks the $($promise.Kind), and the name is missing in the line '$unpairedOpening'."
        }
    }

    foreach ($name in $unpaired | Where-Object { -not $Derived.ContainsKey($_) } | Sort-Object) {
        Add-Finding "B" "${place}, ${name}: the name stands in the line '$unpairedOpening', and no green row of $Module.tla lists it."
    }
}

# The block of witnesses ends at the first text after a blank line that is no bullet. Text directly under a bullet
# continues it in Markdown, so it is reported as a wrapped bullet and does not end the block.
function Test-WitnessBlock {
    param([string]$Module, [string[]]$Lines, [System.Collections.Generic.HashSet[string]]$Derived)

    $opening = "Shown reachable, so not to be assumed:"
    $place = "PROMISES.md, $Module"
    $stated = New-NameSet
    $blocks = 0
    $misplaced = $false

    for ($index = 0; $index -lt $Lines.Count; $index++) {
        $line = $Lines[$index].Trim()
        if (-not $line.StartsWith("Shown reachable, so not to be assumed", [StringComparison]::Ordinal)) {
            if ($blocks -gt 0 -and -not $misplaced -and ($line.StartsWith("|") -or $line.StartsWith("Checked without a negative pair:", [StringComparison]::Ordinal))) {
                $misplaced = $true
                Add-Finding "B" "${place}: the block '$opening' has to come after the table and the line of unpaired names."
            }

            continue
        }

        $blocks++
        if ($blocks -gt 1) {
            Add-Finding "B" "${place}: the section has more than one block '$opening'."
        }

        if ($line -cne $opening) {
            Add-Finding "B" "${place}: the block opens with '$line', and the line has to be '$opening' alone."
        }

        $bullets = 0
        $blankBefore = $true
        while ($index + 1 -lt $Lines.Count) {
            $line = $Lines[$index + 1].Trim()
            $isBullet = $line -cmatch "^[-*+](\s|$)"
            if ($line -and -not $isBullet -and ($blankBefore -or $bullets -eq 0)) {
                break
            }

            $index++
            $blankBefore = -not $line
            if (-not $line) {
                continue
            }

            if (-not $isBullet) {
                Add-Finding "B" "${place}: '$line' continues a witness bullet, and a bullet has to stand on one line."
                continue
            }

            $bullets++
            if ($line -cnotmatch '^- `([A-Za-z0-9_]+)` at `([A-Za-z0-9_]+)`: \S') {
                Add-Finding "B" "${place}: the witness bullet '$line' has to be a dash, the name in backticks, the word at, the row in backticks, a colon and a sentence."
                continue
            }

            $pair = "$($Matches[1]) at $($Matches[2])"
            if (-not $stated.Add($pair)) {
                Add-Finding "B" "${place}: the witness $pair has more than one bullet."
            }
        }

        if ($bullets -eq 0) {
            Add-Finding "B" "${place}: the block '$opening' has no bullet."
        }
    }

    foreach ($pair in $Derived | Where-Object { -not $stated.Contains($_) } | Sort-Object) {
        Add-Finding "B" "${place}: the witness $pair has no bullet under '$opening'."
    }

    foreach ($pair in $stated | Where-Object { -not $Derived.Contains($_) } | Sort-Object) {
        Add-Finding "B" "${place}: a bullet states the witness $pair, and the matrices give no such witness."
    }
}

# Derived from the rows alone, so a contradiction among the configurations is reported with or without the file.
$witnessesByModule = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
$derivedByModule = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
$specificationNames = [System.Collections.Generic.List[string]]::new()
foreach ($specification in $rows | ForEach-Object Specification | Sort-Object -Unique -CaseSensitive) {
    $module = $specification -creplace "\.tla$", ""
    $specificationNames.Add($module)
    $specificationRows = @($rows | Where-Object { $_.Specification -ceq $specification })
    $derivedByModule[$module] = Get-DerivedPromise $specificationRows
    $witnessesByModule[$module] = Get-DerivedWitness $specificationRows
}

if (-not (Test-Path -LiteralPath $PromisesPath -PathType Leaf)) {
    Add-Finding "B" "PROMISES.md is missing."
}
else {
    $sections = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $current = $null
    foreach ($line in Get-Content -LiteralPath $PromisesPath) {
        if ($line -cmatch "^## (.*)$") {
            $module = $Matches[1].Trim()
            $current = [System.Collections.Generic.List[string]]::new()
            if ($sections.ContainsKey($module)) {
                Add-Finding "B" "PROMISES.md has more than one section '$module'."
            }
            else {
                $sections[$module] = $current
            }
        }
        elseif ($null -ne $current) {
            $current.Add($line)
        }
    }

    foreach ($module in $specificationNames) {
        if ($sections.ContainsKey($module)) {
            Test-PromiseSection $module $sections[$module].ToArray() $derivedByModule[$module]
            Test-WitnessBlock $module $sections[$module].ToArray() $witnessesByModule[$module]
        }
        else {
            Add-Finding "B" "PROMISES.md has no section for $module, which is the specification of at least one row."
        }
    }

    foreach ($module in $sections.Keys | Where-Object { -not $specificationNames.Contains($_) } | Sort-Object) {
        Add-Finding "B" "PROMISES.md has a section '$module', which is the specification of no row."
    }
}

# Check C: README.md names every configuration a matrix names, and no other.
$readmePath = Join-Path $PSScriptRoot "README.md"
if (-not (Test-Path -LiteralPath $readmePath -PathType Leaf)) {
    Add-Finding "C" "README.md is missing."
}
else {
    $rowNames = New-NameSet @($rows | ForEach-Object Name)
    $mentions = [System.Collections.Generic.Dictionary[string, System.Collections.Generic.List[int]]]::new([StringComparer]::Ordinal)
    $number = 0
    foreach ($line in Get-Content -LiteralPath $readmePath) {
        $number++
        foreach ($match in [regex]::Matches($line, "\bMC[A-Z][A-Za-z0-9]*\b")) {
            if (-not $mentions.ContainsKey($match.Value)) {
                $mentions[$match.Value] = [System.Collections.Generic.List[int]]::new()
            }

            $mentions[$match.Value].Add($number)
        }
    }

    foreach ($row in $rows) {
        if (-not $mentions.ContainsKey($row.Name)) {
            Add-Finding "C" "README.md does not mention $($row.Name), which $($row.Matrix).matrix names."
        }
    }

    foreach ($name in $mentions.Keys | Where-Object { -not $rowNames.Contains($_) } | Sort-Object) {
        Add-Finding "C" "README.md mentions $name at line $($mentions[$name] -join ', '), and no matrix names it."
    }
}

# Check D: each matrix has a runner in both shapes, and each runner reads the matrix of its own name. Comment
# lines are left out, because a runner that only mentions its matrix does not read it.
foreach ($matrix in $matrixNames) {
    foreach ($runner in "$matrix.ps1", "$matrix.sh") {
        if (-not $scriptFiles.Contains($runner)) {
            Add-Finding "D" "$matrix.matrix has no runner $runner."
        }
    }
}

foreach ($runner in $scriptFiles | Where-Object { $_ -cmatch "\.(ps1|sh)$" } | Sort-Object) {
    $own = "$([IO.Path]::GetFileNameWithoutExtension($runner)).matrix"
    if (-not $matrixFiles.Contains($own)) {
        Add-Finding "D" "$runner has no matrix $own."
    }

    $code = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot $runner) | Where-Object { $_ -notmatch "^\s*#" }) -join "`n"
    $named = @([regex]::Matches($code, "[A-Za-z0-9_-]+\.matrix\b") | ForEach-Object Value | Sort-Object -Unique -CaseSensitive)
    if ($named -cnotcontains $own) {
        Add-Finding "D" "$runner does not read $own."
    }

    foreach ($other in $named | Where-Object { $_ -cne $own }) {
        Add-Finding "D" "$runner names $other, which is not its own matrix."
    }
}

# Check E: each matrix has run whole over the files as they stand.
if (-not $SkipRecord) {
    $records = [System.Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::Ordinal)
    $recordPath = Join-Path $PSScriptRoot "Matrix-Runs.tsv"
    if (Test-Path -LiteralPath $recordPath -PathType Leaf) {
        $number = 0
        foreach ($line in [IO.File]::ReadAllLines($recordPath)) {
            $number++
            if (-not $line.Trim() -or $line.StartsWith("#")) {
                continue
            }

            $fields = $line -split "`t"
            if ($fields.Count -ne 6 -or $fields[1] -cnotmatch "^[0-9a-f]{64}$" -or $fields[2] -cnotmatch "^\d{4}-\d{2}-\d{2}$" -or -not $fields[3] -or $fields[4] -cnotmatch "^\d+$" -or $fields[5] -cnotmatch "^\d+$") {
                Add-Finding "E" "Matrix-Runs.tsv line ${number}: the line is not a matrix, a digest, a date, a TLC version and two row counts separated by tabs."
            }
            elseif ($matrixNames -cnotcontains $fields[0]) {
                Add-Finding "E" "Matrix-Runs.tsv line ${number}: there is no matrix $($fields[0])."
            }
            elseif (-not $records.TryAdd($fields[0], $fields)) {
                Add-Finding "E" "Matrix-Runs.tsv line ${number}: $($fields[0]) already has a line."
            }
        }
    }

    foreach ($matrix in $matrixNames) {
        $remedy = "Run $matrix.ps1 with -Record or $matrix.sh with --record."
        if (-not $records.ContainsKey($matrix)) {
            Add-Finding "E" "Matrix-Runs.tsv has no line for $matrix. $remedy"
            continue
        }

        try {
            $digest = Get-MatrixInputsDigest (Join-Path $PSScriptRoot "$matrix.matrix")
        }
        catch {
            Add-Finding "E" "The inputs digest of $matrix cannot be computed: $($_.Exception.Message)"
            continue
        }

        $record = $records[$matrix]
        if ($record[1] -cne $digest) {
            Add-Finding "E" "The record of $matrix is stale: it carries the digest $($record[1]) and the files give $digest. $remedy"
        }

        $green = @($rows | Where-Object { $_.Matrix -ceq $matrix -and $_.Expected -ceq "green" }).Count
        $red = @($rows | Where-Object { $_.Matrix -ceq $matrix -and $_.Expected -ceq "red" }).Count
        if ($record[4] -cne "$green" -or $record[5] -cne "$red") {
            Add-Finding "E" "The record of $matrix counts $($record[4]) green and $($record[5]) red rows, and the matrix has $green and $red. $remedy"
        }
    }
}

foreach ($finding in $findings) {
    Write-Output $finding
}

if ($findings.Count -gt 0) {
    Write-Output "Findings: $($findings.Count)."
    exit 1
}

$recordNote = if ($SkipRecord) { " The run record was not checked." } else { "" }
Write-Output "$($rows.Count) rows in $($matrixNames.Count) matrices agree with the directory, README.md and PROMISES.md.$recordNote"
exit 0
