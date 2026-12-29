#!/usr/bin/env bash
# Reads a server replay and writes what happened in the round as JSON Lines. See README.md.
# Usage: read_replay.sh <replay.zip> <output.jsonl> [work folder]
# Extra arguments for dotnet build can be given in the BUILD_ARGS environment variable.
set -euo pipefail

replay=$(realpath "$1")
out=$(realpath -m "$2")
tool=$(dirname "$(realpath "$0")")
repo=$(git -C "$tool" rev-parse --show-toplevel)
work=$(realpath -m "${3:-$repo/../replay_reader_builds}")

commit=$(unzip -p "$replay" _replay/replay.yml | sed -n 's/^buildForkVersion: *//p' | tr -d '\r')
if ! [[ $commit =~ ^[0-9a-f]{40}$ ]]; then
    echo "The replay doesn't say which commit it was recorded on." >&2
    exit 1
fi

# A replay can only be read by the exact version that recorded it, so each version gets its own checkout.
src=$work/$commit
bin=$src/bin/Content.IntegrationTests
if [[ ! -f $src/.replay_reader_ready ]]; then
    echo "Building version $commit"
    if [[ ! -d $src ]]; then
        git -C "$repo" cat-file -e "$commit" 2>/dev/null || git -C "$repo" fetch --depth 1 origin "$commit"
        git -C "$repo" worktree add --detach "$src" "$commit"
    fi
    git -C "$src" submodule update --init --recursive --depth 1

    cp "$tool/ReplayAnalysis.cs" "$src/Content.Client/Replay/"
    cp "$tool/ReplayPrototypeDump.cs" "$src/Content.IntegrationTests/Tests/Replays/"
    entry=$src/Content.Client/Entry/EntryPoint.cs
    if ! grep -q ReplayAnalysis "$entry"; then
        sed -i '0,/base.PostInit();/s//base.PostInit();\n            if (System.Environment.GetEnvironmentVariable("REPLAY_PATH") != null)\n                Content.Client.Replay.ReplayAnalysis.Start();/' "$entry"
        grep -q ReplayAnalysis "$entry" || { echo "Could not hook into EntryPoint.cs" >&2; exit 1; }
    fi

    # The build has to match the one players download, or the data format differs.
    args=(-c Release -v q -nologo -clp:ErrorsOnly -p:FullRelease=true ${BUILD_ARGS:-})
    dotnet build "$src/Content.IntegrationTests/Content.IntegrationTests.csproj" "${args[@]}"

    # Everything runs from here, because the client's own build folder is missing most libraries.
    # Release builds expect packaged resources next to them.
    mkdir -p "$bin/Resources"
    cp -rsf "$src/RobustToolbox/Resources/." "$bin/Resources/"
    cp -rsf "$src/Resources/." "$bin/Resources/"

    # Some details only exist on the server, such as which prototypes are game rules.
    REPLAY_OUT=$src/protos.json dotnet test "$src/Content.IntegrationTests/Content.IntegrationTests.csproj" \
        -c Release --no-build --filter "FullyQualifiedName~ReplayPrototypeDump"

    # The client loads its own code from its resources.
    mkdir -p "$bin/Resources/Assemblies"
    ln -sf "$bin"/Content.{Client,Shared,Shared.Database}.dll "$bin/Resources/Assemblies/"
    find "$bin/runtimes/linux-x64/native" -type f -exec ln -sf {} "$bin/" \;

    cp -r "$tool/launcher/." "$src/replay_launcher"
    dotnet build "$src/replay_launcher/ReplayLauncher.csproj" -c Release -v q -nologo -clp:ErrorsOnly \
        -p:ClientBin="$bin" -o "$src/replay_launcher/out" ${BUILD_ARGS:-}
    touch "$src/.replay_reader_ready"
fi

echo "Reading replay"
cd "$bin"
REPLAY_PATH=$replay REPLAY_PROTOS=$src/protos.json REPLAY_OUT=$out \
    dotnet "$src/replay_launcher/out/ReplayLauncher.dll" --headless --self-contained \
    --cvar res.texturepreloadingenabled=false --cvar res.rsipreloadingenabled=false > "$out.log" 2>&1 \
    || { tail -n 20 "$out.log" >&2; exit 1; }

if grep -q 'HashOk":false' <(head -n 1 "$out"); then
    echo "The build doesn't match the replay, so the output can't be trusted." >&2
    exit 1
fi
echo "Wrote $out"
