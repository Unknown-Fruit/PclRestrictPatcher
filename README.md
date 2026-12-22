# PclRestrictPatcher v1.6 — removes the download / modpack restrictions from PCL

> Patches a PCL main executable (`Plain Craft Launcher 2.exe`) that you already own locally, so that
> **Download → Install** and **Modpack install** work again. It writes a **patched copy**; the original file is never modified.
>
> Supports **PCL 2.99.0.0 and 2.99.0.1** (Snapshot / Release); 2.99.0.1 added extra entry-hiding that this version also undoes.
>
> **Open source.** The complete patcher source code ships inside this package (`src/`) and is released under the
> MIT licence — see [§8](#8-source-code-licence-and-building).

---

## 1. What it changes

Starting with PCL 2.99, downloading the Minecraft game itself and installing modpacks were both disabled — and part of that
was done at compile time (code was removed), so the missing pieces have to be rebuilt at the IL level.

**Backend patches (2.99.0.0 and 2.99.0.1):**

| # | Location | As shipped | After patching |
|---|---|---|---|
| 1 | `PCL.PageDownloadInstall.LoaderInit` | builds a dummy loader named `"关闭下载"` ("download disabled") whose delegate throws immediately | swapped back to the real loader the app already contains: `ModDownload.DlClientListLoader` |
| 2 | dead-end restriction methods (e.g. `_Closure$__._Lambda$__3-0`) | `throw new Exception("…no longer provides MC download…")` | body replaced with `ret` |
| 3 | `ModModpack.ModpackInstall(File, InstanceName, Logo)` | after detecting the pack type it just `throw`s; the following `Select Case` dispatch was removed by the compiler as unreachable | dispatch restored to match upstream: CurseForge(0) / HMCL(1) / MMC(2) / MCBBS(3) / Modrinth(4) / launcher-bundled archive(9) / anything else = plain archive |
| 4 | `ModModpack.ModpackInstall()` (no arguments) | body replaced with a single hint message | restored: pick a modpack file → call the 3-argument overload |

**Entry-restoration patches (only present from 2.99.0.1, where the update notes say "MC download entries removed"):**

| # | Location | As shipped in 2.99.0.1 | After patching |
|---|---|---|---|
| 5 | `PCL.PageDownloadLeft..ctor` | after `InitializeComponent()` it collapses `ItemInstall` ("vanilla game") and the `LabResource` ("community resources") heading, forces the default page to Mod and checks `ItemMod` | the four extra statements are removed, so the ctor is identical to 2.99.0.0 and the install entry is visible again |
| 6 | `PCL.PageResource.set_PageType` | `BtnSearchInstallModPack.Visibility = Collapsed` unconditionally | restored to `value == ModPack ? Visible : Collapsed`, i.e. the "install modpack" button shows for modpack search results |
| 7 | `PCL.PageSelectRight.McInstanceListUI` | "no versions" page hard-codes `BtnEmptyDownload.Visibility = Collapsed` | restored to `Visible` (its `Loaded` handler still applies the `UiHiddenPageDownload` setting) |

Nothing else is touched. Output is `<name>.patched.exe`. On 2.99.0.0 patches 5–7 find no matching code and are skipped, so the
same binary works for both versions.

### What you get from the modpack fix

- **Downloading a modpack from the Download page**: the downloaded `.zip` / `.mrpack` is handed to `ModpackInstall`
  again and installed into the selected instance folder (`versions\<instance>`), instead of just sitting there as a file.
- **"Install modpack" from the home page / drag & drop / version pages**: the file picker (zip / rar / mrpack) shows up
  again and installs the pack you choose.
- Supported formats are the same as in the unrestricted upstream builds: CurseForge, HMCL, MMC (MultiMC), MCBBS,
  Modrinth, launcher-bundled archives, and a plain-archive fallback when the type cannot be detected.

## 2. Supported targets

| Build | Patches | Notes |
|---|---|---|
| 2.99.0.0 (Snapshot / Release) | 4 | entry patches find nothing, correctly skipped |
| 2.99.0.1 (Release, build 415) | 7 | entry hiding present, restored |
| 2.99.1.1 (Snapshot, build 420) | 4 | `RestrictMcDownload` removed and the entry hiding dropped, so entry patches correctly report 0 |
| 2.99.2.0 (Snapshot build 422 / Release build 421) | 4 | same layout as 2.99.1.1; both builds patched and verified (JIT, ilverify, smoke launch) |

The tool matches on IL patterns, not on fixed file offsets, so a re-signed/relinked build of the same version still works.
Requires Windows with .NET Framework 4.8 (bundled with Windows 10/11).

## 3. Usage

Command line:

```bat
PclRestrictPatcher.exe "C:\path\to\Plain Craft Launcher 2.exe"
PclRestrictPatcher.exe "C:\path\to\rls.exe" -o "C:\path\to\PCL_patched.exe"
```

Everything is applied in one pass: the download-page loader, the modpack installer, and (on 2.99.0.1) the hidden entries.
The updater is **not** touched — the launcher keeps its normal update check.

Drag & drop: drop your PCL executable onto `PclRestrictPatcher.exe`; a `.patched.exe` is written next to it.

Notes:

- Default output is `<original name>.patched.exe`; the original file is not overwritten.
- **Run the patched copy from a normal disk folder** (e.g. `D:\PCL\`). Running it from `%TEMP%`, from inside an archive,
  or via "double-click directly inside a zip" triggers PCL's own "please extract PCL before using it" self-check and exits.
- Close any running PCL instance first, otherwise the new copy exits on the single-instance mutex (exit code 4).
- Run `PclRestrictPatcher.exe -h` for usage.

## 4. Verification performed

Each supported build was patched and checked:

- Every modified method was pre-compiled with `RuntimeHelpers.PrepareMethod` — all pass (no "Common Language Runtime
  detected an invalid program").
- The patched methods were checked with `ilverify`: no stack/type errors. The only remaining note is passing `null` to a
  nullable parameter in the no-argument overload — "not verifiable but runnable", the same class of note the official build has.
- Decompiled output confirms: `LoaderInit` points at `ModDownload.DlClientListLoader`, `ModpackInstall`'s dispatch matches
  the upstream source line for line, and on 2.99.0.1 the `PageDownloadLeft` ctor is byte-for-byte equivalent to 2.99.0.0's.
- Backward compatibility: patching a 2.99.0.0 build leaves `set_PageType` untouched (its conditional form differs from the
  2.99.0.1 hard-coded form, and the matcher refuses to touch it).
- Patched copies start from an ordinary folder: main window appears, `Responding=True`, no `E` (error) lines in PCL's log.

## 5. Known limitations

- The no-argument `ModpackInstall()` no longer wraps the work in a background thread (the original did). Parsing a very
  large modpack may briefly freeze the UI; functionality is unaffected.
- If a future PCL version changes these code paths, the tool reports "no patchable sites found" instead of guessing.
- Modpack installation still needs network access to download the actual mods/loaders; that part is untouched, so failures
  there are network/source issues rather than patching issues.

---

## 6. Legal notice and disclaimer — please read

1. This tool **contains, hosts and distributes no PCL files** and **provides no download links of any kind**.
   In particular it **does not provide any way to obtain the PCL Snapshot build** — that build is paid; obtain it through
   official channels for yourself and do not redistribute paid copies.
2. Use this tool only on a copy that **you legitimately own**.
3. Modifying third-party software may violate its licence or terms of use, and may cause the program to misbehave,
   corrupt data or lose the ability to update. Back up the original file first. Whether and how you use this tool,
   and all consequences of doing so, are your own responsibility.
4. This tool is provided **"AS IS"**, without warranty of any kind, express or implied, including but not limited to
   merchantability, fitness for a particular purpose and non-infringement. The author accepts no liability for any direct
   or indirect damages arising from the use of, or inability to use, this tool.
5. For **learning and interoperability research** only. Do not use it commercially, do not redistribute the patched
   program, and do not use it to circumvent any paid or licensing mechanism.

---

## 7. Package contents

```
dist/
├─ PclRestrictPatcher.exe   main program (.NET Framework 4.8)
├─ Mono.Cecil.dll           IL read/write library (MIT licence) — must sit next to the exe
├─ README.md                this file
├─ LICENSE                  MIT licence for the patcher source
└─ src/
   ├─ PclRestrictPatcher.csproj   project file (net48, Mono.Cecil 0.11.5)
   ├─ Program.cs                  CLI, patch orchestration, embedded-resource assembly resolver
   ├─ ModpackPatch.cs             the ModpackInstall rebuild (dispatch + file picker)
   ├─ EntryPatch.cs               PCL 2.99.0.1 entry-hiding undo (download page item, modpack button, empty-page button)
```

Diagnostics: `PclRestrictPatcher.exe --dump <exe> <methodName>` prints the IL and exception-handler regions of the given
method(s) — useful when a future version needs investigating.

---

## 8. Source code, licence and building

### Licence

The patcher is **open source under the MIT licence** (see `LICENSE`). You may use, study, modify, merge, publish,
distribute, sublicense and sell it, provided the copyright notice and permission notice are kept.

This licence covers **the patcher only**. It grants nothing with respect to Plain Craft Launcher, which is third-party
software owned by its respective authors; no PCL files are included in this package.

### Full source included

The complete source ships in `src/` — nothing is held back, no obfuscation, no closed components other than the
`Mono.Cecil` build dependency (MIT, restored from NuGet):

| File | What it does |
|---|---|
| `Program.cs` | entry point, CLI/`--dump` handling, the two download-page patches (`LoaderInit` loader swap, restriction `throw` → `ret`, hint removal), and `EmbeddedResourceResolver` — PCL embeds its own dependencies (MeloongCore, PCLCS, Newtonsoft.Json…) as resources, and this resolver feeds them to Cecil so no external DLLs are needed |
| `ModpackPatch.cs` | rebuilds `ModModpack.ModpackInstall`: restores the `PackType` dispatch (CurseForge/HMCL/MMC/MCBBBS/Modrinth/launcher-archive/plain-archive) and the no-argument file-picker overload, including the `leave`-inside-`try` handling required by the method's `finally` |
| `EntryPatch.cs` | undoes the 2.99.0.1 entry hiding: trims the `PageDownloadLeft` ctor back to its 2.99.0.0 form, restores the conditional in `PageResource.set_PageType`, and flips the hard-coded `Collapsed` on the empty-page download button. Each matcher verifies the surrounding IL shape (no branches / no calls) so older builds where the code differs are skipped rather than corrupted |
| `PclRestrictPatcher.csproj` | `net48` project, single NuGet dependency `Mono.Cecil` |

### Building from source

```bat
cd src
dotnet build -c Release
```

Output: `src\bin\Release\PclRestrictPatcher.exe` — copy it next to `Mono.Cecil.dll` (or keep the build output folder as is,
which already contains it).

Requirements: .NET SDK (any recent version) or Visual Studio 2022+; the produced binary targets .NET Framework 4.8.

### How the matching works (for maintainers)

The tool never relies on hard-coded file offsets. It walks the IL with Mono.Cecil and matches:

- the restriction *message* (a substring of the exception/hint text) to find guarded code,
- the dummy loader `"关闭下载"` (download disabled) followed by a `newobj PCL.ModLoader/LoaderTask\`2::.ctor` to find the download-page loader,
- `ModModpack` method shapes (parameter counts, local types such as `LoaderCombo\`1<string>` / `ZipArchive`) to rebuild the
  modpack dispatch.

If a future PCL version restructures these, the tool prints "no patchable sites found" and leaves the file untouched rather
than corrupting it. Field notes worth keeping: the `leave` that returns from `ModpackInstall` must sit exactly where the
original `throw` was (placing it on a branch target makes the CLR reject the method), and each `InstallPack*` call must be
fed exactly as many arguments as that method declares (e.g. `InstallPackCompress` takes only `(File, Archive)`).

For the entry patches, shape matters too: 2.99.0.1 hard-codes `Collapsed`, while 2.99.0.0 built the same line from a
condition (`beq`/`br` + `Settings.Get`). The matchers therefore refuse any range containing a branch or a call, so an older
build is skipped instead of silently flipped.

---

## 9. Version history

| Version | Date | Changes |
|---|---|---|
| 1.6 | 2026-12 | source, console output and messages are now English-only; repository moved to a clean layout |
| 1.5 | 2026-12 | removed the `patch-disable-upd` group: the updater is left alone again (the maintainer completed sponsorship verification, so updates are no longer blocked) |
| 1.4 | 2026-12 | added the `patch-disable-upd` group (`UpdatePatch.cs`) for 2.99.1.1; verified against 2.99.1.1 build 420, 2.99.0.1 build 415 and 2.99.0.0 |
| 1.3 | 2026-11 | support for PCL 2.99.0.1: added the three download-entry restorations (`EntryPatch.cs`); verified 2.99.0.0 still gets exactly the original four patches |
| 1.2 | 2026-11 | source code and MIT licence shipped in the package; English README |
| 1.1 | 2026-10 | modpack install restored (`ModpackPatch.cs`): pack-type dispatch and the no-argument file picker |
| 1.0 | 2026-10 | first release: download-page loader swap + restriction `throw`/hint removal |

---

## 10. Repository and publishing

This repository holds **the patcher source only** — no PCL binaries, no decompiled PCL code, no paid Snapshot builds.
`.gitignore` enforces that, so a `publish` cannot accidentally commit them.

```
toolkit/                              <- repository root
├─ PclRestrictPatcher/                source (Program.cs, ModpackPatch.cs, EntryPatch.cs, csproj)
├─ build-dist.ps1 / build-dist.cmd    build + assemble dist/ + zip
├─ publish.ps1    / publish.cmd       build-dist, then git commit (+ tag) and push
├─ .github/workflows/build.yml        CI: build on push; on a `v*` tag create a Release with the zip
├─ README.md / LICENSE
└─ dist/, *.zip                       generated, git-ignored
```

### One-time setup

```bat
git config --global user.name  "your name"
git config --global user.email "your email"
git remote add origin https://github.com/<you>/<repo>.git
```

Authentication uses **Git Credential Manager** (installed with Git for Windows): the first push opens a browser login and
stores the credential in Windows Credential Manager. No token is stored in this repository and no script receives one.

### Publishing a release

```bat
publish.cmd -Message "feat: support 2.99.1.1" -Tag v1.4
```

It builds, packages, commits, tags and pushes. CI then attaches the zip to the `v1.4` release automatically — there is no
manual upload step. Use `-NoPush` to only build and commit locally.