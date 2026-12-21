# Licensing

S1Interop uses two licenses. The tools are GPL-3.0-only. Everything S1Interop puts into your mod is MIT-0 (MIT No Attribution). Using S1Interop does not place your mod under the GPL, and you do not need to credit S1Interop.

## GPL-3.0-only: the tools

The S1Interop command-line tool, the compiler, the core library, the `S1Interop.Generators` and `S1Interop.Analyzers` analyzer assemblies, and their tests are licensed under the [GNU General Public License v3.0 only](LICENSE). If you modify and redistribute these tools, the GPL applies to your changes.

## MIT-0: the runtime and generated output

The following are licensed under [MIT-0](LICENSE-MIT-0), even where the source that produces them lives in a GPL-licensed file of this repository:

- **The runtime library.** `S1Interop.Runtime.dll` and the source it is built from.
- **Generated output.** Any source code, IL, metadata, or other content that S1Interop writes into your project, its build output, or its distribution. This includes compiler-lowered sources and assemblies, files the compiler emits under `obj`, source emitted by `S1Interop.Generators`, `.s1interop/authoring` companions, and code inserted by `migrate` or `sdkgen`.
- **Project scaffolding.** Files that `s1interop new`, `setup`, or `init` create or copy into your project, including `.s1interop/S1Interop.Compiler.props`, `.s1interop/S1Interop.Compiler.targets`, and starter source such as `Mod.cs`.

You can use, modify, and distribute these in mods with any license, including closed-source mods. MIT-0 has no attribution requirement: you do not need to include a license notice, credit S1Interop, or keep the metadata described below.

`S1Interop.Runtime.dll` still records its license in its assembly metadata (`AssemblyMetadata("License", "MIT-0")`) so anyone inspecting the file can identify it.

## Contributions

By contributing to this repository, you agree that your contribution is licensed under GPL-3.0-only and that any part of it that becomes runtime library code, generated output, or project scaffolding as described above is also licensed under MIT-0.

## Third-party code

This document covers only S1Interop's own code. Game assemblies, MelonLoader, Il2CppInterop, Harmony, and other dependencies keep their own licenses. S1Interop does not grant any rights to Schedule I game code or assets.
