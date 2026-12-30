# Windows 多乐器离线验收

默认沿用九键手碟。`tiandian@preview-1` 需要当前进程的 `ROCOMUSIC_INSTRUMENT_PREVIEW=true`，只有 R、T、Y 三个音高从宣传片测得。其余键位音高为试算。音色使用手碟参考，持续时间按音符时值模拟。真实按键输出只允许验证过的九键手碟配置。预览开关不能解锁天钿的按键输出、校准或窗口捕获。

## 导入和切换

- 导入主站导出的 JSON 或键位 TXT 时使用文件的乐器修订，读取已经换好的音符。JSON 中的毫秒会换为秒，键位 TXT 按秒读取，旧数字简谱仍可导入。不要重复按来源移调。
- 原始 MIDI 带音高与轨道。实验模式导入来源未指定的 MIDI 时从保留音高开始。需要按简谱换乐器时，先确认「原谱」使用的乐器。选择保留音高存在缺音时可逐个定位，主动选择智能适配后再核对改动。
- 在「在线下载」粘贴主站详情或练习链接时识别文件版本、目标和换谱方式。重复下载同版本时复用本地记录。手动搜索时优先使用 `/api/catalog`。旧网站没有该接口时，仅普通搜索可退回网页列表。文件版本不存在时不自动换成其他版本。
- 选择新乐器时停止原计划。每件乐器保存自己的键位、按键时长和八度。调换两个键不会清空编配。改变音高映射时视为本地调音。音高、配置修订和编配方式参与编配缓存计算。
- v1 谱库第一次写入前在谱库旁生成 `library.json.v1.bak`。已存在其他内容的备份会另起文件名。备份失败会中止写入。关闭实验开关后，实验记录保留，可改回手碟。恢复旧版前先关闭应用、另存当前谱库，并保留导入的原始文件。

## 本地检查

需要 PowerShell 7、.NET 8 和已还原的依赖。在 Windows 仓库根目录执行。目录检查默认对照相邻的 `../rocomusic-master`，也可通过 `ROCOMUSIC_ROOT` 指定配套主站。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:ROCK_MUSIC_NO_HOTKEYS = '1'
$env:ROCO_CHECK_LOCAL_DD = '0'
$env:ROCO_CHECK_LIVE_CATALOG = '0'
& ./scripts/Test-InstrumentCatalog.ps1
$sdk = & ./scripts/packaging/Find-DotnetSdk.ps1
& $sdk build RocoPlayer.sln -c Release --no-restore --nologo
& $sdk run --project tests/csharp-music -c Release --no-build
& $sdk run --project tests/csharp-playback -c Release --no-build
& $sdk run --project tests/csharp-desktop -c Release --no-build
& $sdk run --project tests/csharp-desktop -c Release --no-build -- --instruments
```

跨端实测可将 `ROCO_WEB_EXCHANGE` 指向主站浏览器测试生成的目录。音乐测试会用实际读取器打开 `web-exchange.json` 和 `web-exchange.txt`，比较目标、音高、轨道和时间。桌面专项使用独立谱库、隐藏窗口和本地模拟响应，不需要登录或连接游戏。

## 下一修订

主站的 `src/lib/instruments/catalog.json` 与 `tests/fixtures/instrument-map.json` 是配置和对照用例的来源。同步到 `src/RocoPlayer/Assets/instruments.json` 和 `tests/csharp-music/fixtures/instrument-map.json` 后运行校验。新增音色或触发规则需要单独验证。等游戏更新后逐键实测、核对长按、松键、连打与和弦能力，再决定是否启用新修订。不要直接修改实验修订含义。
