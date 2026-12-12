# Build from a Unity project

`unibench build --project PATH` defaults to the host target and Mono. Pass `--backend il2cpp` to change the backend. The `ios-arm64` target defaults to IL2CPP.

Install the Unity CLI on your PATH and the editor patch named in the project's `ProjectSettings/ProjectVersion.txt`. Use a licensed editor with the intended standalone build module. From this checkout, the following PowerShell commands diagnose a project, build it, and list the cases available in the resulting player.

```powershell
$cli = "src/UniBench.Cli"
dotnet run -c Release --project $cli -- doctor --project "C:/work/My Game" --target win-x64
$manifest = dotnet run --no-build -c Release --project $cli -- build --project "C:/work/My Game" --target win-x64 --backend il2cpp
if ($LASTEXITCODE -eq 0) {
    $build = Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json
    dotnet run --no-build -c Release --project $cli -- list --player $build.player --headless
}
```

On macOS, the same flow builds natively with `--target macos-arm64`. This example uses `jq` to read the manifest.

```sh
cli=src/UniBench.Cli
dotnet run -c Release --project $cli -- doctor --project "$HOME/work/My Game" --target macos-arm64
manifest=$(dotnet run --no-build -c Release --project $cli -- build --project "$HOME/work/My Game" --target macos-arm64 --backend mono) &&
    dotnet run --no-build -c Release --project $cli -- list --player "$(jq -r .player "$manifest")" --headless
```

`doctor` emits JSON with the pinned and selected editor, release-player variations, architecture and toolchain. Filter it with `--backend mono`, `il2cpp` or `coreclr`. A candidate has the detected prerequisites. An unavailable lane includes a reason. A filtered unavailable lane returns a failing exit code. Desktop targets are `win-x64` and `macos-arm64`. For a physical iPhone or iPad, use `ios-arm64` with IL2CPP. For example, to try CoreCLR with an installed alternate editor, pass `--editor-version 7000.0.0a23 --backend coreclr` to both commands.

`build` copies `Assets`, `Packages`, `ProjectSettings` and local file dependencies to a temporary workspace. It uses the project's UniBench dependency when present and supplies the bundled UPM package otherwise. It runs `unity pipeline install` in that copy, then invokes the build through `unity run` with the selected platform. It uses the enabled project scenes in order, or creates one empty scene for a project with no enabled scenes. Projects that read custom build inputs from outside the copied directories need to make those inputs available to their build scripts. [Unity Pipeline package](https://docs.unity.com/en-us/unity-cli/unity-pipeline/unity-pipeline-package)

CLI builds disable the Unity splash screen on macOS, Windows and iOS in the staged project. Each invocation writes its player, editor log and Pipeline logs to a unique directory under `--out` (default `artifacts`). On success stdout contains the path to `build.json`. The manifest records the CLI version, build GUID, backend, architecture, scenes and editor version. A compatible local player must return matching metadata during a headless catalog probe to earn `verified`. A cross-build receives `built` after checking the build report and executable architecture. The build timeout defaults to 1,800 seconds.

Repeated builds reuse Unity’s `Library` by default. The cache key includes the absolute project path, selected Unity patch, target and backend. Each build stages fresh project and local package inputs, so edits and deletions reach the next player. Concurrent builds using the same entry wait within the build timeout. A failed or interrupted Unity build discards its working Library.

Use `--cache-dir DIRECTORY` to choose persistent storage on a CI worker, or `--no-cache` for a clean build in a disposable workspace. The default root is the current user’s local application data directory under `UniBench`. The `libraryCache` field in `build.json` records the entry directory and whether the build was `cold`, `reused`, or `disabled`. To reclaim space, delete the entry directory when its builds have finished.

The manifest also records `buildElapsedMs`, the elapsed time in milliseconds from opening the build workspace through publishing its Library cache. This includes any cache lock wait, project staging, the Unity build and player verification. CLI startup and editor discovery happen before this interval.

For a small project with six array-sum cases on an Apple M4 with Unity 6000.6.11f1, one `build --no-cache` invocation took 61 seconds for Mono and 112 seconds for IL2CPP (Release, OptimizeSpeed). These wall times include CLI startup and the catalog probe. Further measurements of the same executable can use `run --player` directly.

## Run on a physical iOS device

Use a Mac with Xcode, the iPhoneOS SDK, `xcrun devicectl`, and iOS Build Support for the selected Unity editor. Give the benchmark app its own iOS bundle identifier in Unity Player Settings. Benchmark assemblies must include the iOS platform. The package’s samples already include it.

1. Export the Xcode project. UniBench stages a private copy, enables `UNIBENCH`, and prints the path to a manifest with `status: exported`. The example uses a shell with `jq`.
2. In Xcode, choose the signing team for the **Unity-iPhone** target. Build the **Release** configuration for a paired device with Developer Mode enabled. Install the signed app using Xcode or `xcrun devicectl device install app --device "$device" /path/to/Game.app`. Stop the Xcode debugging session before collecting results.
3. Use the installed bundle ID with `list` and `run`. Each launch opens that app in the foreground and terminates any previous instance of the same bundle. Keep the device unlocked. The case below comes from the **Chunk Generation** sample.

```sh
manifest=$(unibench build --project "/path/to/Game" --target ios-arm64 --backend il2cpp) &&
    open "$(dirname "$manifest")/$(jq -r .xcodeProjectRelativePath "$manifest")"
xcrun devicectl list devices
device="YOUR_DEVICE_ID"
bundle="com.example.game.benchmark"
unibench list --device "$device" --player "$bundle"
unibench run --device "$device" --player "$bundle" --case chunks.generate/v1 --short
```

Batch, frame and asynchronous operation cases use the player's own clock. After each launch the Mac retrieves the result from the app container and validates the launch token. The run records the device model and iOS version, and supports the usual `report`, suite filters and offline replay. For a live paired comparison, install both builds with distinct bundle IDs and pass `compare --device "$device" --baseline-player "$baseline" --candidate-player "$candidate" --case "$case_id"`. Startup timing, allocation-player collection and headless execution are desktop features. [Unity iOS build and signing workflow](https://docs.unity3d.com/6000.0/Documentation/Manual/iphone-BuildProcess.html)

Each new iOS player records the system thermal state immediately before and after the measured batches, frames or operations, outside the workload timers. The endpoints are stored in each launch’s `trials[].data.thermalStateBefore` and `thermalStateAfter`. The values are `nominal`, `fair`, `serious`, `critical`, or `unknown` for an unrecognized system value. Elevated states appear in the report flags. The CLI requires both observations for every completed iOS measurement. Two equal endpoints can still span a change during the workload. [Apple thermal states](https://developer.apple.com/documentation/foundation/processinfo/thermalstate-swift.enum)

## Player settings

Settings that change generated code or the collector can be set for one build without editing the project. `build`, and `run` or `list` with `--project`, accept:

| Option | Values | Effect |
|---|---|---|
| `--il2cpp-config` | `debug`, `release`, `master` | IL2CPP C++ compiler configuration. `master` adds link-time optimization. `debug` is much slower. |
| `--il2cpp-codegen` | `speed`, `size` | IL2CPP code generation, `OptimizeSpeed` or `OptimizeSize` (fewer generic specializations). |
| `--stripping` | `disabled`, `minimal`, `low`, `medium`, `high` | Managed stripping level. |
| `--incremental-gc` | `on`, `off` | Mono and IL2CPP incremental garbage collection. Changes collection pauses and adds write barriers. |

They apply to the private project copy only. Unset options keep the project's values. IL2CPP options with another backend, or `--incremental-gc` with CoreCLR, are errors rather than ignored. The editor stamps the settings each player was built with, and `build` fails if one differs from the request, for example because a build profile overrides it. Every summary ends with a line such as `Settings: il2cpp release player, C# optimizations on, managed code variant Release, IL2CPP Master OptimizeSpeed, stripping Low, incremental GC disabled, Burst enabled`. Markdown reports list the same settings, as columns when they differ between rows, so two builds with different settings compare side by side:

```sh
unibench run --project path/to/UnityProject --backend il2cpp --il2cpp-config release --case chunks.generate/v1 --out artifacts/release
unibench run --project path/to/UnityProject --backend il2cpp --il2cpp-config master --case chunks.generate/v1 --out artifacts/master
unibench report artifacts/release/run-*/run.json artifacts/master/run-*/run.json --format md
```

Reports flag timings that do not represent a shipped release player: `[development player]`, `[scripts compiled without optimizations]`, `[IL2CPP Debug configuration]`, `[Burst safety checks]` and `[profiler recording]`. A comparison treats every recorded setting as a condition and refuses to mix them unless `--allow-change` names the setting, for example `--allow-change il2cppCompilerConfiguration` to test Master against Release. The names are `il2cppCompilerConfiguration`, `il2cppCodeGeneration`, `managedStrippingLevel`, `incrementalGc`, `managedCodeVariant` and `burstSafetyChecks`.

## Install the CLI from a release

For [v0.2.0](https://github.com/akeit0/UniBench/releases/tag/v0.2.0), download `UniBench.Cli.0.2.0.nupkg` into a directory named `unibench-release`. From the parent directory, use the .NET 10 SDK to install the tool for your user account:

```sh
dotnet tool install --global --source ./unibench-release UniBench.Cli --version 0.2.0
unibench --version
```

`--source` makes the directory containing the downloaded package the only package source for this install. Use the Unity package from the same release tag in your project. [Unity package installation](benchmarks.md#install-the-unity-package) · [.NET tool installation](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-tool-install)

## Install the CLI from a checkout

To use the shorter `unibench` command locally, pack and install the tool from this checkout.

```sh
dotnet pack src/UniBench.Cli -c Release -o artifacts/packages
dotnet tool install UniBench.Cli --version 0.2.0 --source ./artifacts/packages --tool-path ./artifacts/tools
./artifacts/tools/unibench --help
./artifacts/tools/unibench --version
```

With this local install, substitute `./artifacts/tools/unibench` for `unibench` in the examples.
