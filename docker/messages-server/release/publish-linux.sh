#!/usr/bin/env bash
# The GitHub release of a promoted server image's Linux package, for messages-server-promote.yml (docs/release.md, "Server
# image channels"; chosen 2026-11-12). The release is on the public source repository, at the commit's src-<12 hex> tag,
# so its "latest" address is the newest promotion's package:
#
#   https://github.com/<repository>/releases/latest/download/messages-server-linux-x64.tar.gz (and .sha256, install-proxmox.sh and its .sig)
#
#   publish-linux.sh check                                      before anything moves: the token is there and can write releases
#   publish-linux.sh publish --tag src-<12 hex> --version <version> --image <name>@sha256:<64 hex> --assets <folder from package-linux.sh>
#
# Publishing makes the release as a draft when there is none, adds to the draft any of its files it lacks (a run stopped half
# way, run again), and only then publishes it as latest. The repository's immutable releases (2026-11-30) let nothing be added to
# a published release, and nobody sees a draft, so a published release always holds every file. Files are never replaced: a
# release promoted again, or rolled back to, is only marked latest, keeping its bytes so servers comparing the .sha256 do not
# reinstall.
#
# Needs gh, GH_TOKEN (MESSAGES_SOURCE_RELEASE_TOKEN: Contents read and write on that repository only) and SOURCE_REPOSITORY.
set -euo pipefail

fail() { echo "publish-linux: $*" >&2; exit 1; }
say() { echo "publish-linux: $*"; }

repo=${SOURCE_REPOSITORY:-}
[[ "$repo" =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ ]] || fail "SOURCE_REPOSITORY must be <owner>/<repository>."
token_help="Add a fine-grained token with Contents read and write on $repo as the Actions secret MESSAGES_SOURCE_RELEASE_TOKEN (docs/release.md, \"Server image channels\")."

check() {
    [ -n "${GH_TOKEN:-}" ] || fail "MESSAGES_SOURCE_RELEASE_TOKEN is missing, so the Linux package cannot be published and nothing was moved. $token_help"
    gh api "repos/$repo" --jq .full_name >/dev/null 2>"$work/error" \
        || fail "MESSAGES_SOURCE_RELEASE_TOKEN cannot read $repo (expired, revoked or for another repository: $(tail -n 1 "$work/error")); nothing was moved. $token_help"
    # Only a write shows the token may write: a draft release, never published and seen only by the repository's owners, made and
    # removed again. Its name is not a tag, and a draft makes no tag.
    local id
    id=$(gh api -X POST "repos/$repo/releases" -f tag_name="release-write-check-${GITHUB_RUN_ID:-local}" -f name="Write check" \
         -F draft=true --jq .id 2>"$work/error") \
        || fail "MESSAGES_SOURCE_RELEASE_TOKEN cannot make releases on $repo ($(tail -n 1 "$work/error")); nothing was moved. $token_help"
    [[ "$id" =~ ^[0-9]+$ ]] || fail "the write check's draft release has no id; nothing was moved."
    gh api -X DELETE "repos/$repo/releases/$id" >/dev/null 2>"$work/error" \
        || fail "the write check's draft release $id could not be removed ($(tail -n 1 "$work/error")); remove it on GitHub. Nothing was moved."
    say "MESSAGES_SOURCE_RELEASE_TOKEN can make releases on $repo."
}

publish() {
    local tag="" version="" image="" assets=""
    while [ $# -gt 0 ]; do
        case "$1" in
            --tag|--version|--image|--assets)
                [ $# -ge 2 ] || fail "$1 needs a value."
                case "$1" in --tag) tag=$2 ;; --version) version=$2 ;; --image) image=$2 ;; --assets) assets=$2 ;; esac
                shift 2 ;;
            *) fail "unknown option $1." ;;
        esac
    done
    [[ "$tag" =~ ^src-[0-9a-f]{12}$ ]] || fail "--tag must be src-<12 hex>."
    [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "--version must be three numbers."
    [[ "$image" =~ ^[a-z0-9][a-z0-9./_-]*@sha256:[0-9a-f]{64}$ ]] || fail "--image must name the image by its digest."
    [ -n "$assets" ] && [ -d "$assets" ] || fail "--assets must be package-linux.sh's folder."
    local files=("messages-server-$version-linux-x64.tar.gz" "messages-server-$version-linux-x64.tar.gz.sig" "messages-server-$version-linux-x64.tar.gz.sha256"
                 messages-server-linux-x64.tar.gz messages-server-linux-x64.tar.gz.sig messages-server-linux-x64.tar.gz.sha256 install-proxmox.sh install-proxmox.sh.sig)
    local file
    for file in "${files[@]}"; do [ -s "$assets/$file" ] || fail "$assets has no $file."; done

    # The release at the tag, published or a draft. GitHub's lookup by tag finds only a published one (2026-11-30), so the list is searched.
    gh api --paginate "repos/$repo/releases?per_page=100" --jq '.[] | select(.tag_name == "'"$tag"'") | "\(.id) \(.draft)"' >"$work/found" 2>"$work/error" \
        || fail "could not list the releases of $repo ($(tail -n 1 "$work/error"))."
    local id="" draft=""
    case "$(wc -l < "$work/found" | tr -d ' ')" in
        0)
            gh api "repos/$repo/git/ref/tags/$tag" --jq .ref >/dev/null 2>"$work/error" || fail "$repo has no tag $tag ($(tail -n 1 "$work/error"))."
            local notes="The Linux package of Message Link Server $version (linux-x64), for install-proxmox.sh and the nightly update."$'\n'"Made from $image, promoted to stable."
            id=$(gh api -X POST "repos/$repo/releases" -f tag_name="$tag" -f name="Message Link Server $version" -f body="$notes" -F draft=true \
                 -f make_latest=false --jq .id 2>"$work/error") || fail "could not make the draft release at $tag ($(tail -n 1 "$work/error"))."
            draft=true
            say "made the draft release at $tag." ;;
        1)
            read -r id draft < "$work/found"
            say "the release at $tag exists$([ "$draft" = true ] && echo ", as a draft")." ;;
        *) fail "$repo has more than one release at $tag. Delete the drafts on GitHub and run this again." ;;
    esac
    [[ "$id" =~ ^[0-9]+$ ]] || fail "the release at $tag has no id."
    # Each file the release holds: its name, GitHub's state for it (an upload that failed part way stays as a "starter" with nothing in it), its digest and id.
    assets_of() {
        gh api "repos/$repo/releases/$id" --jq '.assets[] | "\(.name) \(.state) \(.digest // "-") \(.id)"' >"$work/existing" 2>"$work/error" \
            || fail "could not read the release at $tag ($(tail -n 1 "$work/error"))."
    }
    assets_of

    local missing=() name state digest asset
    if [ "$draft" != true ]; then
        for file in "${files[@]}"; do
            # Releases published before the installer was signed (#330) have no install-proxmox.sh.sig, and a rollback to one must still
            # make it the latest: the image's tags have already moved by then.
            [ "$file" != install-proxmox.sh.sig ] || continue
            awk -v want="$file" '$1 == want && $2 == "uploaded" { found = 1 } END { exit !found }' "$work/existing" || missing+=("$file")
        done
        [ ${#missing[@]} -eq 0 ] || fail "the published release at $tag lacks ${missing[*]}, which can't be added to a published release; promote a newer build."
        say "the release holds every file; nothing was added."
    else
        # What an earlier attempt left: a failed upload is removed and made again; a whole file must be these same bytes (the package is reproducible), or
        # the release would pair one attempt's package with another's .sha256.
        local whole=()
        while read -r name state digest asset; do
            for file in "${files[@]}"; do
                [ "$name" = "$file" ] || continue
                if [ "$state" != uploaded ]; then
                    gh api -X DELETE "repos/$repo/releases/assets/$asset" >/dev/null 2>"$work/error" \
                        || fail "could not remove the failed upload of $file from the draft at $tag ($(tail -n 1 "$work/error"))."
                    say "removed a failed upload of $file."
                    continue
                fi
                [ "$digest" = "sha256:$(sha256sum "$assets/$file" | cut -d ' ' -f 1)" ] \
                    || fail "the draft release at $tag already holds a different $file. Delete the draft on GitHub and run this again."
                whole+=("$file")
            done
        done < "$work/existing"
        for file in "${files[@]}"; do
            printf '%s\n' "${whole[@]}" | grep -qxF "$file" || missing+=("$file")
        done
        if [ ${#missing[@]} -gt 0 ]; then
            local paths=()
            for file in "${missing[@]}"; do paths+=("$assets/$file"); done
            gh release upload "$tag" --repo "$repo" "${paths[@]}"
            say "added ${missing[*]}."
        fi
        # Published only as the bytes made here: once published, nothing in it can change.
        assets_of
        for file in "${files[@]}"; do
            awk -v want="$file" -v digest="sha256:$(sha256sum "$assets/$file" | cut -d ' ' -f 1)" '$1 == want && $2 == "uploaded" && $3 == digest { found = 1 } END { exit !found }' \
                "$work/existing" || fail "the draft release at $tag doesn't hold this $file whole; nothing was published."
        done
        gh api -X PATCH "repos/$repo/releases/$id" -F draft=false -f make_latest=true >/dev/null
        say "published the release at $tag."
    fi

    gh release edit "$tag" --repo "$repo" --latest >/dev/null
    local latest
    latest=$(gh api "repos/$repo/releases/latest" --jq .tag_name)
    [ "$latest" = "$tag" ] || fail "the latest release is $latest, not $tag."
    say "the latest release is $tag: https://github.com/$repo/releases/latest/download/messages-server-linux-x64.tar.gz"
    if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
        echo "- The Linux package $version is the latest release of $repo ($tag)." >> "$GITHUB_STEP_SUMMARY"
    fi
}

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
case "${1:-}" in
    check) check ;;
    publish) shift; publish "$@" ;;
    *) fail "give check or publish." ;;
esac
