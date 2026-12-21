---
title: Everyday development
description: Edit your mod, rebuild it, and keep its local references current.
uid: s1interop.common-tasks
---

# Everyday development

Run these commands from the compiler project created in [Build your first mod](first-mod.md).

For a complete example of accessing game objects, start with [Write game code](writing-code.md).

## Edit and rebuild

Write C# in your mod's source files using ordinary game and Unity namespaces. Keep compiler-generated files under `obj` unchanged.

```console
dotnet build -c Release -p:S1InteropCompilerRuntime=Mono
dotnet build -c Release -p:S1InteropCompilerRuntime=Il2Cpp
```

Run the builds one at a time. Close the game before replacing its mod DLL, then launch it and exercise the changed feature. [Test and distribute a mod](distributing-mods.md) lists the files to deploy.

## Update the tool

To update an existing global installation to the version used by these guides:

```console
dotnet tool update --global S1Interop --version 0.1.0-alpha.3
```

This updates the tool used to create new projects. Existing projects keep their pinned compiler and build imports; a global update does not change them.

## Update an existing project

A compiler project pins its own tool version in `.config/dotnet-tools.json` and keeps a copy of the build files in `.s1interop`. Update both. From the project folder, in PowerShell:

```powershell
dotnet tool update S1Interop --version 0.1.0-alpha.3
dotnet tool run s1interop -- new ..\S1InteropFresh --apply
Copy-Item ..\S1InteropFresh\.s1interop\S1Interop.Compiler.* .\.s1interop\ -Force
Remove-Item ..\S1InteropFresh -Recurse -Force
```

The first command updates the pinned tool. The others create a throwaway project with the new tool, copy its two build files over yours, and delete it. No command refreshes `.s1interop` in place yet.

Then delete the project's `bin` and `obj` folders, rebuild both runtimes, and ship the IL2CPP output with the `S1Interop.Runtime.dll` produced by that build. From alpha.3 the runtime is versioned, and a mod built with alpha.2 or earlier does not load with it; see [Test and distribute](distributing-mods.md).

## Restore a fresh checkout

Keep the project's `.config/dotnet-tools.json` and `.s1interop` build files in source control. Restore the pinned tool:

```console
dotnet tool restore
```

Each developer configures their own ignored `local.build.props`. Follow [Local game paths](local-paths.md) when setting up another machine.

## Update game references

Update both installations to the same game patch version. Launch the IL2CPP installation with MelonLoader to regenerate its interop assemblies, then close it.

```console
dotnet tool run s1interop -- doctor .
```

Build both outputs again. The build verifies game versions and native reference provenance. If an installation moved, update its path in `local.build.props` before running doctor.

## Diagnose a failed build

Start with the first error. Missing dependencies, changed game APIs, and unsupported compiler operations need different fixes. [Troubleshooting](troubleshooting.md) explains how to identify them.

Keep a small source example when reporting a compiler gap. Include the tool, game, and MelonLoader versions, plus the failing runtime.
