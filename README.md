<div align="center">

# DotNet Bundle Studio

**Extract · Inspect · Decompile · Edit · Repack**

A Windows desktop tool for .NET single-file bundle extraction, unpacking, assembly editing and rebuilding.

[![Releases](https://img.shields.io/github/v/release/YehoshuAI/DotNetBundleStudio?label=release&color=5865f2)](https://github.com/YehoshuAI/DotNetBundleStudio/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64-24292f)](#system-requirements)
[![Issues](https://img.shields.io/github/issues/YehoshuAI/DotNetBundleStudio)](https://github.com/YehoshuAI/DotNetBundleStudio/issues)

[Download & releases](https://github.com/YehoshuAI/DotNetBundleStudio/releases) · [Report an issue](https://github.com/YehoshuAI/DotNetBundleStudio/issues) · [YehoshuAI](https://github.com/YehoshuAI)

</div>

## What is DotNet Bundle Studio?

DotNet Bundle Studio is a desktop utility for inspecting and modifying supported .NET single-file applications. It combines a **bundle extractor and unpacker**, a **C# and IL decompiler**, an **assembly editor** and a **bundle repacker** in one workspace.

It is designed for developers, software analysts and researchers who need a convenient local workflow for applications they own or are authorized to inspect and modify.

## Screenshots

### Overview

![DotNet Bundle Studio overview](docs/screenshots/overview.webp)

### Decompiler — Assembly Explorer

![DotNet Bundle Studio decompiler and Assembly Explorer](docs/screenshots/decompiler.webp)

### Repack

![DotNet Bundle Studio reconstruction settings](docs/screenshots/repack.webp)

## Key features

| Feature | Description |
| --- | --- |
| Bundle extraction | Inspect manifest entries and extract files into a separate workspace. |
| Compressed bundles | Extract and rebuild supported compressed .NET single-file bundles, including self-contained applications. |
| Bundle repack | Rebuild supported bundles using the original AppHost or a compatible alternative; optionally reuse unchanged payloads. |
| Assembly Explorer | Browse managed types, methods, fields, properties, events, references, resources and metadata. |
| C# decompilation and IL | Switch between decompiled C# and IL; search, copy and export code. |
| Assembly editing | Compile supported method edits and make bounded member changes; validate before saving. |
| Save Module | Update the selected assembly, optionally create a backup and repack after saving. |
| Integrity checks | Validate workspace manifests, SHA-256 payload integrity and compatibility. |
| Authenticode awareness | Detect signed executables and warn that rebuilding invalidates the original signature. |
| Local workflow | No target debugger; designed for offline static inspection. |
| Interface | English, Brazilian Portuguese and Spanish. |

## How to unpack and repack a .NET single-file executable

1. Open the executable in DotNet Bundle Studio.
2. Inspect the bundle and choose an extraction workspace.
3. Extract the bundled files.
4. Open a supported managed assembly in the Assembly Explorer to view C# or IL.
5. If authorized, edit a supported method, validate the changes and save the module.
6. In Repack, select the extracted workspace. The original bundle path is normally recovered from the workspace metadata.
7. Rebuild and test the resulting executable separately. Original files are preserved by default.

Keep backups and only modify software you have permission to modify.

## Compatibility and limitations

- Supports recognized .NET single-file bundle formats and supported managed assembly editing operations. Compatibility depends on the bundle format, AppHost and application structure.
- Supports compressed and uncompressed bundles, including self-contained deployments, where the format is recognized.
- Native AOT applications are a different binary format and are not a supported decompilation/repack target.
- This is not a general-purpose debugger, native disassembler, or unrestricted C# compiler.
- Some signed, mixed-mode, obfuscated or structurally complex assemblies cannot be edited safely. Validation may reject unsupported changes.
- Repacking does not preserve the validity of the original Authenticode signature. Static checks do not prove runtime correctness.

## How does it fit alongside other .NET tools?

Standalone bundle extractors such as sfextract focus on accessing embedded files. Tools such as ILSpy and dnSpyEx focus on managed assembly analysis and related workflows. DotNet Bundle Studio combines supported single-file extraction, decompilation, editing and reconstruction in one desktop workspace. It does not aim to replace every feature of those tools.

## System requirements

- Windows x64.
- Microsoft Edge WebView2 Runtime.
- The self-contained Windows x64 build includes the .NET 10 runtime; no separate .NET installation is needed to start it. Some C# editing operations still require compatible target-framework reference packs.

## Build from source

Install the .NET 10 SDK and the WebView2 Runtime on Windows. From the repository root, run:

```powershell
.\Publish-Windows-x64.ps1
```

The publish profile bundles managed and native dependencies, disables trimming and Native AOT, and enables self-extraction for compatibility with file-based assembly inspection. The script refuses loose DLLs or unexpected binary output and produces a SHA-256 checksum. The WebView2 browser Runtime is still an external prerequisite. See [THIRD-PARTY.md](THIRD-PARTY.md) for notices. No separate open-source license has been granted; dependency licenses remain applicable.

## Downloads and release status

Visit the [Releases page](https://github.com/YehoshuAI/DotNetBundleStudio/releases) for published downloads.


## Frequently asked questions

**Can I extract a compressed self-contained .NET executable?**  
Supported single-file bundle formats can be extracted, including compressed self-contained bundles.

**Can I recompile a method in an extracted DLL and repack the executable?**  
Yes, for supported managed method edits. The Save Module and Repack workflows are designed to work together. Always validate the rebuilt application.

**Does the program execute or debug the target assembly?**  
No. The core inspection workflow is static; there is no integrated debugger.

**Does a repacked executable keep its digital signature?**  
No. Changes to a signed executable invalidate its original Authenticode signature.

## Support

Use [Issues](https://github.com/YehoshuAI/DotNetBundleStudio/issues) to report a reproducible problem. Include the application version, Windows version, relevant bundle format and steps to reproduce. Remove sensitive data, credentials, private paths and proprietary code from screenshots or logs.

For reporting security issues, see [SECURITY.md](SECURITY.md).

---

<div align="center">

**Created by [YehoshuAI](https://github.com/YehoshuAI)**

</div>
