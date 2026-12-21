# Troubleshooting

Start with the first failing diagnostic. These fixes apply to compiler projects created by the default `s1interop new` command.

## Missing tool or failed restore

From the project directory, run `dotnet tool restore`, then `dotnet tool run s1interop -- compiler --help`. The project uses its pinned compiler, even if you have a different version installed globally.

If NuGet cannot find that version, check that the manifest uses a [published version](https://www.nuget.org/packages/S1Interop). Keep the tool manifest and `.s1interop` build imports from the same scaffold generation. Contributors testing local packages should follow [Test a source build](../contributors/source-builds.md).

## Rejected game references or versions

Run `dotnet tool run s1interop -- doctor .` and check both paths in the ignored `local.build.props`. Paths must name the installation roots. Compiler authoring needs Mono metadata even for an IL2CPP output; IL2CPP builds also need generated native references from a matching patch version. Launch the native installation with MelonLoader to generate those references before building.

Doctor checks local reference availability. The build's installation verifier checks game versions and native generation provenance. Preserve the exact failure and correct the installation pair rather than bypassing verification.

## A prebuilt library fails in the native build

`S1C910` means a declared `S1InteropNativeReference` cannot stand in for its authoring reference. The message names the cause: the file is missing, no reference with the same file name exists for authoring, the same file was given for both roles, or the two builds have different versions. Reference the library's Mono build normally, declare its IL2CPP build, and take both from one release.

`CS7069` naming a game type at a call into a prebuilt library means the IL2CPP compilation still sees the library's Mono build. Declare its IL2CPP build as shown in [prebuilt libraries with two builds](compiler-adoption.md#prebuilt-libraries-with-two-builds).

`S1C911` and `S1C912` come from `compiler check-pair`, which library authors run on their own two builds. `S1C911` lists gaps that are not in the baseline: fix the IL2CPP build or accept the IDs in the baseline. `S1C912` lists baseline entries that no longer match a gap: remove them.

## Ordinary game source fails in the native build

Compiler projects should keep their ordinary `ScheduleOne.*` imports. Verify that the project imports both compiler build files and builds through its pinned tool. Keep your ordinary author source and report unsupported compiler operations with a small reproducer.

`S1IC001` or `S1IC002` indicates missing or ambiguous target metadata. Other `S1IC` diagnostics identify unsupported runtime adaptation. Preserve the original source, the diagnostic, and a small reproducer. See the [compiler support and limits](compatibility.md) before interpreting successful compilation as equivalent gameplay behavior.

## The compiler-built mod fails to load

Deploy the output for that runtime. IL2CPP also requires the adjacent matching `S1Interop.Runtime.dll` in `UserLibs`. Do not deploy game references or authoring metadata. Close the game before replacing DLLs, and inspect the first relevant MelonLoader failure. All compiler-built mods loaded together must use compatible runtime support generations.

## Generator or migration errors

For existing projects using the older S1I generator diagnostics or migration tools, see [Legacy troubleshooting](legacy-troubleshooting.md) under Advanced.

## Still stuck?

[Report a problem](reporting-issues.md) with the failing command or in-game steps, relevant versions, and the first error. A small source example helps, but is not required to open an issue.
