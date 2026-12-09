---
name: build-and-deploy
description: Build, NativeAOT-publish, deploy, smoke-test, and run Core unit/integration tests for ThirdEar across WSL2 and Windows. Use whenever compiling, publishing, deploying, or verifying changes.
---

# Build, Publish, Deploy & Verification Workflow

## 1. Run `ThirdEar.Core` Unit & Live Model Integration Tests (Linux `.NET 11` SDK)

Run after any edit to `src/ThirdEar.Core/` or `tests/ThirdEar.Tests/`:

```bash
THIRDEAR_TEST_MODELS_DIR=/home/arad/.gemini/antigravity-cli/brain/8c064675-fb81-4b6b-b2cb-cf79c9868fd9/scratch/models \
  /home/arad/.local/share/dotnetup/dotnet/dotnet test /home/arad/scratchpad/ThirdEar/tests/ThirdEar.Tests/ThirdEar.Tests.csproj -c Release
```

- If `THIRDEAR_TEST_MODELS_DIR` is unset, live Sherpa-ONNX model tests still pass/skip gracefully or use locally cached models.
- Never run Linux `dotnet build ThirdEar.slnx` — `ThirdEar.App` requires Windows `XamlCompiler.exe` and MSVC `link.exe`.

---

## 2. Publish NativeAOT WinUI 3 (`win-x64`) from WSL2 via Windows `dotnet.exe`

### Critical WSL2 ↔ Windows Rules
1. **Always stage to a native NTFS temp folder** (e.g., `/mnt/c/Users/Arad/AppData/Local/Temp/thirdear_aot_build`) so Windows `dotnet.exe`, `XamlCompiler.exe`, `MakePri.exe`, `ilc.exe`, and `link.exe` run on NTFS with zero `\\wsl.localhost\...` UNC path stalls.
2. **Never invoke `cmd.exe /c`** from a Linux CWD (it stalls/warns on UNC paths). Invoke `"/mnt/c/Program Files/dotnet/dotnet.exe"` directly from `cd "$BUILD_DIR"` with `< /dev/null`.
3. **Never pass a POSIX path (`/mnt/c/...`) to Windows `dotnet.exe -o`!** Always pass a relative path like `-o publish_out` (otherwise Windows creates `C:\mnt\c\...`).
4. **Always terminate any running `ThirdEar.exe`** before `rsync`ing to `C:\Users\Arad\AppData\Local\ThirdEar\app\` so Windows doesn't reject writes to locked binaries.

### Full Build + Publish + Deploy Script

```bash
set -e
BUILD_DIR=/mnt/c/Users/Arad/AppData/Local/Temp/thirdear_aot_build
rm -rf "$BUILD_DIR"
mkdir -p "$BUILD_DIR/src/ThirdEar.Core" "$BUILD_DIR/src/ThirdEar.App"
cp /home/arad/scratchpad/ThirdEar/Directory.Build.props "$BUILD_DIR/"
rsync -a --exclude='bin/' --exclude='obj/' /home/arad/scratchpad/ThirdEar/src/ThirdEar.Core/ "$BUILD_DIR/src/ThirdEar.Core/"
rsync -a --exclude='bin/' --exclude='obj/' /home/arad/scratchpad/ThirdEar/src/ThirdEar.App/ "$BUILD_DIR/src/ThirdEar.App/"

cd "$BUILD_DIR"
"/mnt/c/Program Files/dotnet/dotnet.exe" publish src/ThirdEar.App/ThirdEar.App.csproj \
    -c Release \
    -r win-x64 \
    -p:Platform=x64 \
    -p:PublishAot=true \
    -o publish_aot < /dev/null

powershell.exe -NoProfile -Command 'Get-Process ThirdEar -ErrorAction SilentlyContinue | Stop-Process -Force' < /dev/null || true

NTFS_APP="/mnt/c/Users/Arad/AppData/Local/ThirdEar/app"
WSL_PUB="/home/arad/scratchpad/ThirdEar/publish/win-x64"
mkdir -p "$NTFS_APP" "$WSL_PUB"
rsync -a --delete "$BUILD_DIR/publish_aot/" "$NTFS_APP/"
rsync -a --delete "$BUILD_DIR/publish_aot/" "$WSL_PUB/"
rm -rf "$BUILD_DIR"
```

---

## 3. Mandatory Post-Publish Verification Checklist

Always verify **every** NativeAOT publish on the live Windows host — never assume a clean compile means zero runtime CsWinRT AOT exceptions:

1. **Binary sanity:**
   - `ThirdEar.exe` (~11 MB) has CLR directory `(0, 0)` (pure NativeAOT), embedded WinRT manifest (~126 KB containing `Microsoft.UI.Xaml.Application`), and `ThirdEar.pri` (~2.3 MB containing `App.xbf`, `Styles.xbf`, `MainWindow.xbf`, `SettingsWindow.xbf`).
   - `coreclr.dll`, `ThirdEar.dll`, and any `*naudio*` DLLs must be **absent**.
   - `Microsoft.ui.xaml.dll` (note lowercase `ui.xaml` on ext4!), `Microsoft.WindowsAppRuntime.dll`, `sherpa-onnx-c-api.dll`, `onnxruntime.dll`, `Assets/ThirdEar.ico`, and `Assets/ThirdEar.png` must be present.
2. **Live launch + crash & audio check:**
   ```bash
   DIAG="/mnt/c/Users/Arad/AppData/Local/ThirdEar/audio-diag.log"
   CRASH="/mnt/c/Users/Arad/AppData/Local/ThirdEar/crash.log"
   DIAG_BEFORE=0; [ -f "$DIAG" ] && DIAG_BEFORE=$(stat -c%s "$DIAG")
   CRASH_BEFORE=0; [ -f "$CRASH" ] && CRASH_BEFORE=$(stat -c%s "$CRASH")

   powershell.exe -NoProfile -Command '
   $sw = [System.Diagnostics.Stopwatch]::StartNew()
   $p = Start-Process -FilePath "C:\Users\Arad\AppData\Local\ThirdEar\app\ThirdEar.exe" -PassThru
   for ($i = 0; $i -lt 100; $i++) {
       $p.Refresh()
       if ($p.HasExited) { Write-Output "EXITED_EARLY code=$($p.ExitCode)"; break }
       if ($p.MainWindowHandle -ne 0) { Write-Output "WINDOW_SHOWN at $($sw.ElapsedMilliseconds)ms"; break }
       Start-Sleep -Milliseconds 25
   }
   Start-Sleep -Milliseconds 1500
   $p.Refresh()
   Write-Output "STILL_ALIVE=$(-not $p.HasExited)"
   if (-not $p.HasExited) { $p.CloseMainWindow() | Out-Null; Start-Sleep -Milliseconds 400; if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
   ' < /dev/null

   [ -f "$DIAG" ] && tail -c +$((DIAG_BEFORE + 1)) "$DIAG"
   CRASH_AFTER=0; [ -f "$CRASH" ] && CRASH_AFTER=$(stat -c%s "$CRASH")
   echo "crash.log delta: $((CRASH_AFTER - CRASH_BEFORE)) bytes"
   [ "$CRASH_AFTER" -gt "$CRASH_BEFORE" ] && tail -c +$((CRASH_BEFORE + 1)) "$CRASH"
   ```
   - Expected: `WINDOW_SHOWN` in ~150–300 ms, `STILL_ALIVE=True`, `crash.log delta: 0 bytes`, and both `START [System]` and `START [Microphone]` logged in `audio-diag.log`.
