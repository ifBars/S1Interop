# Release readiness

The current published version is **0.1.0**. It is experimental, not a stable release. Do not reuse a published version for changed package contents.

## Primary workflow

The `S1Interop` tool package provides one `s1interop` command, including the source compiler. `new` creates a compiler project with ordinary ScheduleOne source, a pinned local tool manifest and matching build imports. Developers restore that tool, configure matching game installations with `setup`, check them with `doctor`, and build the same source for each runtime. There is no separate compiler CLI to install.

Compiler projects use Mono game metadata for authoring. IL2CPP builds also require the matching native installation and generated interop assemblies. Runtime selection chooses the output; it does not switch mod source to an IL2CPP conditional branch. Existing source selects `MONO` for both outputs. See [Source compiler](https://github.com/ifBars/S1Interop/blob/main/docs/SOURCE_COMPILER.md) for tested behaviors and unresolved compatibility gaps.

The compiler starter does not depend on `S1Interop.Generators` or automatically deploy into a game. IL2CPP compiler outputs include the shared `S1Interop.Runtime.dll`. Follow the [distribution guide](https://github.com/ifBars/S1Interop/blob/main/docs/docfx/articles/distributing-mods.md) for files and placement.

## 0.1.0 changes

- First version without a prerelease label. The tool, the compiler and runtime ABI 1.0 are the ones alpha.3 and alpha.4 shipped; the label changes so that stable libraries such as S1API can depend on `S1Interop.Analyzers` without a prerelease dependency.
- `S1IC050` says plainly that a mod which builds once per runtime can keep doing so and suppress the warning.
- The compiler remains experimental. The gates below still decide what the documentation may claim.

## Alpha.4 changes

- The new `S1Interop.Analyzers` package holds analyzers only. Its first rule, `S1IC050`, warns when a mod calls a library member marked `[DirectGameAccess]` in a build the source compiler does not drive.
- The tool, the compiler, the generator package and runtime ABI 1.0 are unchanged apart from the version. Existing compiler projects do not need new build files.

## Alpha.3 changes

- The shared `S1Interop.Runtime.dll` has a runtime ABI version (1.0) in place of an exact build signature. Mods built with alpha.2 or earlier must be rebuilt.
- `S1InteropNativeReference` pairs a prebuilt library's Mono and IL2CPP builds; `compiler check-pair` reports members that do not map between them; `compiler build-runtime` builds the shared runtime without lowering a mod.
- Compiler build files evaluate under .NET Framework MSBuild, so projects load and build in Visual Studio.
- Existing compiler projects pick up build-file fixes only by replacing their `.s1interop` build files along with the pinned tool.

## Alpha.2 changes

- Compiler dispatch, reference preparation and lowering are consolidated into the tool package. The former compiler executable project is removed.
- The default scaffold uses the compiler, pins local tooling and preserves ordinary game source. Setup records local paths in an ignored file; builds verify the game pair and native generation provenance.
- The compiler automatically adapts supported casts, components, collections, callbacks and reflection from metadata. It also restores recognized failed event accessors. These features do not establish unrestricted game or language compatibility.
- README, onboarding, command help and existing-mod guidance lead with the compiler. Older workflows have explicit legacy navigation and scaffold options.
- Package tests install the actual candidate into an isolated cache and validate the compiler workflow separately from legacy generator compatibility. Optional local game paths enable both real-reference compiler builds from saved setup.
- Repository builds use the .NET 8 SDK family. A pinned DocFX build must pass before publication.

### Retained legacy compatibility

`new --legacy-generator`, `new --backend-neutral`, declarations and generator migration remain available. The separate `S1Interop.Generators` package supplies their Roslyn 4.8 generator and opt-in build integration. Its game-reference, deployment, runtime-import, typed-helper and injected-constructor features belong to that workflow; they are not requirements for the compiler starter. Alpha.2 also fixes UnityEvent listener removal and runtime detection in this legacy surface. Keep its package version aligned and validate it independently while it remains supported.

## Runtime ABI version

`S1InteropRuntimeAbi` in `src/S1Interop.Compiler` defines the `major.minor` ABI version of the generated `S1Interop.Runtime.dll`. Lowered mods require the major they were built with and at least their minor. Decide the bump from the runtime's public surface, which the `RuntimeAbiSurfaceMatchesBaseline` compiler contract compares with `tests/S1Interop.Compiler.Tests/RuntimeAbi/<major>.<minor>.txt`:

- No public surface change, including private implementation fixes: keep the version.
- Public types or members only added: bump the minor and record a new baseline for it. The new baseline must contain every line of the previous one.
- Any public type or member removed or changed, including a signature, a parameter name, a default value or a base type: bump the major, reset the minor to 0, and record a new baseline. Every mod built for the previous major must be rebuilt.
- A change to what an existing member does that older mods could not tolerate also needs a major bump. The surface test cannot detect this.

Record a baseline with `dotnet run --project tests/S1Interop.Compiler.Tests -c Release -- --runtime-abi-surface`, redirected to the new file. Baselines are append-only: once a version has been released, never edit or delete its file. Until then, the current version's baseline may still grow. The test checks that minors within a major are consecutive supersets and that no baseline is ahead of `S1InteropRuntimeAbi`; review keeps released files unchanged. Mention every ABI bump in the release notes.

## Automated gate for every candidate

From the repository root in PowerShell, run each command separately and stop on failure:

```powershell
dotnet restore .\S1Interop.sln
dotnet build .\S1Interop.sln -c Release --no-restore
dotnet run --project .\tests\S1Interop.Tests -c Release --no-build -- --portable
dotnet run --project .\tests\S1Interop.Compiler.Tests -c Release --no-build
dotnet pack .\src\S1Interop.Cli -c Release --no-build -o .\artifacts\packages
dotnet pack .\src\S1Interop.Generators -c Release --no-build -o .\artifacts\packages
dotnet pack .\src\S1Interop.Analyzers -c Release --no-build -o .\artifacts\packages
./tests/Test-CompilerPackage.ps1 -PackageDirectory artifacts/packages
./tests/Test-Packages.ps1
dotnet tool restore
dotnet tool run docfx .\docs\docfx\docfx.json --warningsAsErrors
git diff --check
```

Both package scripts require Windows and a .NET 8 SDK. They use isolated tool/package caches so a published package cannot mask a candidate defect. `Test-CompilerPackage.ps1` checks default project creation, pinned restore, compiler help and reference preparation. With game paths, it also checks saved setup, doctor and both builds. `Test-Packages.ps1` validates the explicitly selected legacy generator scaffold and its documentation sample against a small loader contract. It also checks that a mod receives the analyzer package through a library and gets `S1IC050` only in an ordinary build. Neither portable package lane proves live MelonLoader or gameplay behavior.

For local compiler validation against owned, matching game installations:

```powershell
./tests/Test-CompilerPackage.ps1 -PackageDirectory artifacts/packages `
    -MonoGamePath 'C:\Games\ScheduleI-Mono' `
    -Il2CppGamePath 'C:\Games\ScheduleI-Il2Cpp'
```

This builds in a temporary project and does not deploy the result. Keep proprietary references and local evidence out of Git.

## Additional gates before declaring stable

| Gate | Required evidence |
| --- | --- |
| Fresh installation | Install the published tool in an empty cache and follow the compiler guide with the minimum supported SDK. Validate the legacy generator package separately. |
| Beginner path | Follow setup through the first code change on a clean compiler project; confirm loading and its feature separately on Mono and IL2CPP. |
| Real references | Build both compiler outputs against the matching game/loader pair from saved configuration. |
| Existing mods | Evaluate unchanged source and dependencies in controlled compiler projects. Separate outdated author APIs from lowering failures, then verify applicable runtime behavior. |
| Gameplay | Exercise representative mod features on both backends, including saves and multiplayer where relevant. |
| Release contract | State supported SDK/game/loader versions, tested scope, known failures and changes since the previous package. |
| Public artifacts | Verify the tag, GitHub release assets, NuGet package versions and hosted documentation after publication. |

Portable tests and compilation do not complete gameplay gates. Keep the experimental notice until the required evidence is reviewed. Publish a non-proprietary summary of the validated matrix.

## Publication sequence

1. Keep all three package versions and `S1InteropPackageInfo` aligned. Update installation examples and `docs/releases/<version>.md` for the chosen version. The workflow uses that file as the GitHub release body when present.
2. Review the candidate changes and land the release commit after CI and documentation checks pass.
3. When publication is authorized, push the matching `v<version>` tag. The release workflow runs compiler contracts, the package lanes and documentation validation before publishing.
4. Confirm all three packages are downloadable, compare published artifacts with the validated packages, repeat fresh installation against NuGet.org and check hosted docs.
5. Remove the candidate/unpublished notice only after public verification succeeds. Keep unsupported paths explicit.

NuGet publication of three packages is not atomic. If only some publish, inspect the workflow and feed before retrying. Never repack different contents under an already published version.
