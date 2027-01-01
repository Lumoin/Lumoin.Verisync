# What the shell runners share about the run record: which files a matrix rests on, the digest of those files,
# and the line a whole run leaves in Matrix-Runs.tsv. Matrix-Record.ps1 computes the same digest and writes the
# same line for the PowerShell runners and Check-Models.ps1, so a change to either has to be made in both. The
# file is sourced by bash with the tla directory as the current directory, and is not run by itself.

# The modules the module file $1 names in EXTENDS or INSTANCE, one per line, whether they are local or belong
# to the toolchain. A keyword inside a comment introduces nothing, so comments are taken out first. Block
# comments nest, and a line comment opens only outside a block comment.
referenced_modules() {
    LC_ALL=C awk '
        { text = text $0 "\n" }
        END {
            depth = 0
            code = ""
            while (length(text) > 0) {
                if (depth == 0) {
                    if (!match(text, /\(\*|\\\*/)) {
                        code = code text
                        break
                    }

                    opening = substr(text, RSTART, 2)
                    code = code substr(text, 1, RSTART - 1) " "
                    text = substr(text, RSTART + 2)
                    if (opening == "(*") {
                        depth = 1
                    } else {
                        text = substr(text, index(text, "\n"))
                    }
                } else {
                    if (!match(text, /\(\*|\*\)/)) {
                        break
                    }

                    if (substr(text, RSTART, 2) == "(*") {
                        depth++
                    } else {
                        depth--
                    }

                    text = substr(text, RSTART + 2)
                }
            }

            gsub(/[^A-Za-z0-9_,]/, " ", code)
            gsub(/,/, " , ", code)
            count = split(code, words, " ")
            for (i = 1; i < count; i++) {
                if (words[i] == "INSTANCE") {
                    print words[i + 1]
                } else if (words[i] == "EXTENDS") {
                    next_word = i + 1
                    print words[next_word]
                    while (next_word + 2 <= count && words[next_word + 1] == ",") {
                        next_word += 2
                        print words[next_word]
                    }
                }
            }
        }
    ' "$1"
}

# The files the matrix $1 rests on, one per line: the matrix, its configurations, its specifications and every
# module of this directory those reach. The names are sorted in the C locale, which is ordinal order.
matrix_input_names() {
    local config spec name known index
    local modules=()

    while IFS=$'\t' read -r config spec _; do
        modules+=("$spec")
    done < <(grep -vE '^[[:space:]]*(#|$)' "$1")

    # The list grows while it is walked, so a module reached through another one is itself read.
    index=0
    known=$'\n'
    while [ "$index" -lt "${#modules[@]}" ]; do
        spec="${modules[$index]}"
        index=$((index + 1))
        case "$known" in
            *$'\n'"$spec"$'\n'*) continue ;;
        esac

        known="$known$spec"$'\n'
        while IFS= read -r name; do
            if [ -f "$name.tla" ]; then
                modules+=("$name.tla")
            fi
        done < <(referenced_modules "$spec")
    done

    {
        printf '%s\n' "$1"
        grep -vE '^[[:space:]]*(#|$)' "$1" | cut -f 1
        printf '%s\n' "${modules[@]}"
    } | LC_ALL=C sort -u
}

# macOS has no sha256sum, and its shasum prints the same shape.
sha256_of_input() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum
    else
        shasum -a 256
    fi | cut -d ' ' -f 1
}

# The digest names exactly what a run of the matrix $1 read. Each file counts by the blob id a commit would
# store for it. git applies the repository's path attributes to a file it is given by name, so the line endings
# of a checkout do not reach the digest.
matrix_inputs_digest() {
    local names=() ids=() listed index

    mapfile -t names < <(matrix_input_names "$1")
    if ! listed=$(git hash-object -- "${names[@]}"); then
        echo "git hash-object did not give an id for every file $1 rests on." >&2
        return 1
    fi

    mapfile -t ids <<< "$listed"
    if [ "${#ids[@]}" -ne "${#names[@]}" ]; then
        echo "git hash-object did not give an id for every file $1 rests on." >&2
        return 1
    fi

    for index in "${!names[@]}"; do
        printf '%s\t%s\n' "${ids[$index]}" "${names[$index]}"
    done | sha256_of_input
}

# Writes the line for the matrix $2 into the record $1, from the digest $3, the TLC version $4 and the counts of
# green rows $5 and red rows $6. The line replaces the matrix's own earlier line where that stands, and every
# other line is kept. It carries nothing about the machine, the user or the directory of the run, because the
# file is published.
write_matrix_record() {
    local record
    record=$(printf '%s\t%s\t%s\t%s\t%s\t%s' "$2" "$3" "$(date -u +%Y-%m-%d)" "$4" "$5" "$6")

    if [ -f "$1" ]; then
        cat "$1"
    else
        cat <<'HEAD'
# The last whole run of each matrix that matched its pins. A runner writes the line of its own matrix when it is
# given the record switch, and Check-Models.ps1 refuses a line whose digest is not that of the files as they stand.
#
# Each row is the matrix, the digest of the files it rests on, the UTC date of the run, the TLC version, and the
# counts of green and red rows, separated by tabs. Lines opening with a hash are ignored.
HEAD
    fi | RECORD_MATRIX="$2" RECORD_LINE="$record" awk -F '\t' '
        !/^#/ && $1 == ENVIRON["RECORD_MATRIX"] {
            if (!written) {
                print ENVIRON["RECORD_LINE"]
                written = 1
            }

            next
        }
        { print }
        END {
            if (!written) {
                print ENVIRON["RECORD_LINE"]
            }
        }
    ' > "$1.tmp" && mv "$1.tmp" "$1"
}
