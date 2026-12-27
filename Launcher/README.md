# HarborWatch Launcher

## Версия 1.1.0

Обычные обновления загружаются с GitHub. Для закрытого теста включите **Steam Test**, выберите доверенную папку, которой с вами поделился автор. Доступ на запись должен быть только у автора. Подойдёт папка с локальной синхронизацией или доступная сетевая папка. Файлы должны быть скачаны полностью.

Лаунчер ищет пару `HarborWatch-Playtest-<версия>-Windows-x64.zip` и `.zip.sha256`, берёт старшую готовую версию, проверяет контрольную сумму и маркер сборки. Папка `HarborWatch-SteamTest` расположена рядом с `HarborWatch`. При смене канала или следующем старте обновляется только выбранная игра. Если общая папка недоступна, установленная версия остаётся доступной. Контрольная сумма выявляет повреждения, доверие к автору обеспечивает доступ к папке.

Для проверки оверлея можно добавить сам лаунчер в библиотеку Steam как стороннюю игру и запустить его оттуда. Откройте одинаковую версию игры до принятия приглашения. Тестовые сборки не загружаются в публичный GitHub Releases.

Standalone Windows x64 application that installs and updates the public HarborWatch Windows build. The private Unity game source is not included.

## For players

1. Download `HarborWatchLauncher.exe` from the official [launcher release](https://github.com/VAN1SH2/HarborWatch-Releases/releases/tag/launcher-v1.1.0).
2. Run the file and choose a parent folder (for example `D:\Games`). A dedicated `HarborWatch` folder is created inside it. Selecting an existing unrelated directory cannot overwrite its contents.
3. Wait for the verified installation and press **Играть**.
4. Once the game is playable, the launcher saves a stable per-user copy under LocalAppData\\HarborWatchLauncher\\app and creates a Desktop shortcut. The original downloaded EXE can be deleted. Existing unrelated shortcuts or files are not overwritten. To upgrade the launcher itself, download and run the new launcher EXE once; the stable shortcut survives. If a shortcut cannot be created, the game remains playable.
5. The next launcher startup checks the public game releases, including beta releases. If GitHub cannot be reached, an existing installed version remains playable.
6. Only the current verified game version is retained after successful updates. Older launcher-managed archives are removed when their contents are verified, without touching unrelated folders or user-added files. If GitHub is unreachable or installation fails, the current game stays intact. If a folder is locked or contains unfamiliar files, it is retained for safety.

There is no requirement to install .NET, Git, Unity, or use an administrator account. The launcher is currently not Authenticode-signed; Windows may show its usual warning for an unsigned downloaded app. Only download it from the official release, and compare the supplied SHA-256 if in doubt.

## Publishing a game update

Publish a normal, non-draft GitHub release in `VAN1SH2/HarborWatch-Releases` with a higher semantic version tag, e.g.:

- tag: `v0.14.0-beta.2`
- artifact: `HarborWatch-0.14.0-beta.2-Windows-x64.zip`
- checksum: `HarborWatch-0.14.0-beta.2-Windows-x64.zip.sha256`

The checksum format is one SHA-256 hex digest, two spaces, then the exact ZIP filename. A top-level `HarborWatch/` folder or game files directly inside the ZIP are supported; the archive must contain `HarborWatch.exe`, `UnityPlayer.dll`, and `HarborWatch_Data/`. GitHub's SHA-256 digest for that asset is used when available, otherwise the companion .sha256 file. Releases with launcher tags (`launcher-v1.0.0`, etc.) never count as game updates.

The game is installed in unique version directories. The global installation state switches only once a verified, complete new version is present. During update cancellation or failure, the prior state is left intact. Once a new complete installation is committed, it is the only retained working version; older verified files are removed. A failed or interrupted update never triggers cleanup. Legacy installations are safely pruned only where their files match verified published archives. Existing running HarborWatch instances must be closed before an update. Game preferences using Unity's normal per-user data path are unaffected.

## Build and verification

Use .NET 10 SDK on Windows x64:
```powershell
dotnet publish -c Release -o publish
```
The resulting `publish/HarborWatchLauncher.exe` is self-contained.
Internal verification entry points take new disposable output directories (not an existing game):
```powershell
.\publish\HarborWatchLauncher.exe --self-test D:\Launcher-Test D:\Launcher-Test.log
.\publish\HarborWatchLauncher.exe --integration-test D:\Launcher-Live D:\Launcher-Live.log
.\publish\HarborWatchLauncher.exe --smoke-ui D:\Launcher-Live D:\Launcher-UI.log
```
To check accumulated legacy folders against the original published ZIPs, use `--legacy-retention-test <new-directory> <log> <beta.1-zip> <beta.2-zip>`. The integration test downloads the real published game, and the UI smoke test opens a native launcher form offscreen and checks Play enablement. The isolated shortcut test takes a new disposable directory, log path, old launcher EXE and existing test game directory: `--shortcut-test <new-directory> <log> <old-exe> <live-test-game>`. It creates shortcuts only in a simulated Desktop and tests the stable target after deleting test download copies.
