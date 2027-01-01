# What the PowerShell runners and Check-Models.ps1 share about the run record: which files a matrix rests on,
# the digest of those files, and the line a whole run leaves in Matrix-Runs.tsv. Matrix-Record.sh computes the
# same digest and writes the same line for the shell runners, so a change to either has to be made in both.

# A keyword inside a comment introduces nothing, so comments are taken out before a module or a configuration
# is read. Block comments nest, and a line comment opens only outside a block comment.
function Remove-TlaComment {
    param([string]$Text)

    $code = [System.Text.StringBuilder]::new()
    $outside = [regex]'\(\*|\\\*'
    $inside = [regex]'\(\*|\*\)'
    $position = 0
    $depth = 0
    while ($position -lt $Text.Length) {
        if ($depth -eq 0) {
            $opening = $outside.Match($Text, $position)
            if (-not $opening.Success) {
                [void]$code.Append($Text, $position, $Text.Length - $position)
                break
            }

            [void]$code.Append($Text, $position, $opening.Index - $position).Append(" ")
            if ($opening.Value -eq "(*") {
                $depth = 1
                $position = $opening.Index + 2
            }
            else {
                $lineEnd = $Text.IndexOf([char]10, $opening.Index)
                $position = if ($lineEnd -lt 0) { $Text.Length } else { $lineEnd }
            }
        }
        else {
            $mark = $inside.Match($Text, $position)
            if (-not $mark.Success) {
                break
            }

            $depth += if ($mark.Value -eq "(*") { 1 } else { -1 }
            $position = $mark.Index + 2
        }
    }

    return $code.ToString()
}

# The modules a module names in EXTENDS or INSTANCE, whether they are local or belong to the toolchain.
function Get-ReferencedModule {
    param([string]$Path)

    $code = Remove-TlaComment ([IO.File]::ReadAllText($Path))
    $words = @(($code -creplace "[^A-Za-z0-9_,]", " ") -creplace ",", " , " -split "\s+" | Where-Object { $_ })
    for ($index = 0; $index -lt $words.Count - 1; $index++) {
        if ($words[$index] -ceq "INSTANCE") {
            $words[$index + 1]
        }
        elseif ($words[$index] -ceq "EXTENDS") {
            $next = $index + 1
            $words[$next]
            while ($next + 2 -lt $words.Count -and $words[$next + 1] -ceq ",") {
                $next += 2
                $words[$next]
            }
        }
    }
}

# The specification itself and every module of the same directory it reaches, as file names.
function Get-LocalModuleClosure {
    param([string]$Directory, [string]$Specification)

    $local = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($path in [IO.Directory]::GetFiles($Directory, "*.tla")) {
        [void]$local.Add([IO.Path]::GetFileName($path))
    }

    $reached = [System.Collections.Generic.List[string]]::new()
    $reached.Add($Specification)
    for ($index = 0; $index -lt $reached.Count; $index++) {
        foreach ($name in Get-ReferencedModule (Join-Path $Directory $reached[$index])) {
            $file = "$name.tla"
            if ($local.Contains($file) -and -not $reached.Contains($file)) {
                $reached.Add($file)
            }
        }
    }

    return $reached.ToArray()
}

# The digest names exactly what a run of the matrix read: the matrix, its configurations, its specifications
# and the local modules those reach. Each file counts by the blob id a commit would store for it. git applies
# the repository's path attributes to a file it is given by name, so the line endings of a checkout do not
# reach the digest. The names are sorted by ordinal comparison, which is the order of sort in the C locale.
function Get-MatrixInputsDigest {
    param([string]$MatrixPath)

    $directory = [IO.Path]::GetDirectoryName($MatrixPath)
    $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$names.Add([IO.Path]::GetFileName($MatrixPath))
    foreach ($line in [IO.File]::ReadAllLines($MatrixPath)) {
        if (-not $line.Trim() -or $line.TrimStart().StartsWith("#")) {
            continue
        }

        $fields = $line -split "`t"
        [void]$names.Add($fields[0])
        if ($names.Add($fields[1])) {
            foreach ($module in Get-LocalModuleClosure $directory $fields[1]) {
                [void]$names.Add($module)
            }
        }
    }

    [string[]]$sorted = @($names)
    [Array]::Sort($sorted, [StringComparer]::Ordinal)

    Push-Location -LiteralPath $directory
    try {
        $ids = @(& git hash-object -- $sorted)
        if ($LASTEXITCODE -ne 0 -or $ids.Count -ne $sorted.Count) {
            throw "git hash-object did not give an id for every file $MatrixPath rests on."
        }
    }
    finally {
        Pop-Location
    }

    $listing = [System.Text.StringBuilder]::new()
    for ($index = 0; $index -lt $sorted.Count; $index++) {
        [void]$listing.Append($ids[$index]).Append("`t").Append($sorted[$index]).Append("`n")
    }

    $hash = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($listing.ToString()))

    return [Convert]::ToHexString($hash).ToLowerInvariant()
}

# The line replaces the matrix's own earlier line where that stands, and every other line is kept. It carries
# nothing about the machine, the user or the directory of the run, because the file is published.
function Write-MatrixRecord {
    param(
        [string]$RecordPath,
        [string]$Matrix,
        [string]$Digest,
        [string]$TlcVersion,
        [int]$Green,
        [int]$Red
    )

    $date = [DateTime]::UtcNow.ToString("yyyy-MM-dd", [Globalization.CultureInfo]::InvariantCulture)
    $record = $Matrix, $Digest, $date, $TlcVersion, $Green, $Red -join "`t"
    $existing = if (Test-Path -LiteralPath $RecordPath -PathType Leaf) {
        [IO.File]::ReadAllLines($RecordPath)
    }
    else {
        "# The last whole run of each matrix that matched its pins. A runner writes the line of its own matrix when it is"
        "# given the record switch, and Check-Models.ps1 refuses a line whose digest is not that of the files as they stand."
        "#"
        "# Each row is the matrix, the digest of the files it rests on, the UTC date of the run, the TLC version, and the"
        "# counts of green and red rows, separated by tabs. Lines opening with a hash are ignored."
    }

    $written = $false
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($line in $existing) {
        if (-not $line.StartsWith("#") -and ($line -split "`t")[0] -ceq $Matrix) {
            if (-not $written) {
                $lines.Add($record)
                $written = $true
            }
        }
        else {
            $lines.Add($line)
        }
    }

    if (-not $written) {
        $lines.Add($record)
    }

    [IO.File]::WriteAllText($RecordPath, ($lines -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
}
