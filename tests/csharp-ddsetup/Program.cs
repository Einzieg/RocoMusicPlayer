using RocoPlayer.DDSetup;
using RocoPlayer.Playback;
using System.Text.Json;

var temp = Directory.CreateTempSubdirectory("RocoPlayer-DDSetupChecks-");
try
{
    var missing = new DriverState(new(false, 0, 0, 0), []);
    var healthy = new DriverState(new(true, 4, 0, 0), [new Device("mock", 0, 8, 0)]);
    var broken = healthy with { Devices = [new Device("mock", 0, 8, 31)] };
    var serviceOnly = healthy with { Devices = [] };
    // Reproduce the three vendor installs and subsequent service-only checks in the reported logs.
    var stopped = new DriverState(new(true, 1, 1077, 0), []);
    var failedEntry = stopped with { Devices = [new Device(@"ROOT\HIDCLASS\0000", 0, 25175041, 37)] };
    int number = 0;
    void Scenario(string name, DriverState initial, int expected, int? vendorExit, bool shouldLaunch = false,
        SetupMode mode = SetupMode.Install, bool pending = false, DriverState? after = null, bool verifyForReal = false,
        DriverState? updated = null, DriverState? updatedAfter = null, bool offer = false, string? detail = null,
        int readyAfter = 1)
    {
        string folder = Directory.CreateDirectory(Path.Combine(temp.FullName, (++number).ToString())).FullName;
        int starts = 0, inspections = 0;
        string marker = Path.Combine(folder, "dd-install-pending.json");
        if (pending) File.WriteAllText(marker, "{}");
        DdDrivers Inspect()
        {
            inspections++;
            if (inspections <= readyAfter) return new(initial, updated ?? missing);
            return new(after ?? initial, updatedAfter ?? updated ?? missing);
        }
        string? verifiedPrefix = null;
        var setup = new DriverSetup(Inspect,
            (_, _) =>
            {
                starts++;
                return new FakeProcess(vendorExit);
            }, verifyForReal ? DriverSetup.VerifyFiles : (_, prefix) => { verifiedPrefix = prefix; return new(); }, _ => { });
        var result = setup.Run(temp.FullName, folder, mode);
        if (result.Code != expected || starts != (shouldLaunch ? 1 : 0) || offer != result.Offer72000 ||
            (detail != null && !result.Message.Contains(detail))) throw new Exception($"{name}: {result}");
        if (shouldLaunch && verifiedPrefix != (mode == SetupMode.Try72000 ? DdPackage.UpdatedFolder : DdPackage.OriginalFolder))
            throw new Exception(name + " wrong driver verification");
        bool timeoutMarker = shouldLaunch && vendorExit == null;
        if (File.Exists(marker) != (pending || timeoutMarker)) throw new Exception(name + " pending marker");
        var lines = File.ReadAllLines(Directory.GetFiles(folder, "*.jsonl").Single());
        using var last = JsonDocument.Parse(lines[^1]);
        if (last.RootElement.GetProperty("code").GetInt32() != expected) throw new Exception(name + " log");
    }

    Scenario("healthy", healthy, 0, null);
    Scenario("missing inspect", missing, 2, null, mode: SetupMode.Inspect);
    Scenario("preflight missing driver", missing, 3, null, mode: SetupMode.CheckInstall, verifyForReal: true);
    Scenario("preflight installed driver", healthy, 0, null, mode: SetupMode.CheckInstall, verifyForReal: true);
    Scenario("preflight existing service", serviceOnly, 2, null, mode: SetupMode.CheckInstall);
    Scenario("preflight existing device only", missing with { Devices = healthy.Devices }, 2, null, mode: SetupMode.CheckInstall);
    Scenario("preflight pending installation", missing, 2, null, mode: SetupMode.CheckInstall, pending: true);
    Scenario("broken service", broken, 2, null);
    Scenario("service without device", serviceOnly, 2, null);
    Scenario("pending", missing, 2, null, pending: true);
    Scenario("missing package", missing, 2, null, verifyForReal: true);
    Scenario("vendor timeout", missing, 3010, null, true);
    Scenario("vendor error", missing, 2, 9, true);
    Scenario("reboot", missing, 3010, 3010, true);
    Scenario("installed", missing, 0, 0, true, after: healthy);
    Scenario("device never ready", missing, 2, 0, true);
    Scenario("exit 1 followed by delayed readiness", missing, 0, 1, true, after: healthy, readyAfter: 4);
    Scenario("exit 1 cannot prove success", missing, 2, 1, true, after: missing);
    Scenario("exit 1 with Code 37", missing, 2, 1, true, after: failedEntry, offer: true, detail: "问题码 37");
    Scenario("preflight Code 37", failedEntry, 2, null, mode: SetupMode.CheckInstall, offer: true, detail: "问题码 37");
    Scenario("registered but no device", stopped, 2, null, mode: SetupMode.CheckInstall, offer: true, detail: "未检测到对应设备");
    Scenario("inspect does not offer to install", failedEntry, 2, null, mode: SetupMode.Inspect, detail: "问题码 37");
    Scenario("recovery declined when installation pending", stopped, 2, null, mode: SetupMode.Try72000, pending: true, detail: "尚未确认完成");
    Scenario("recovery requires previous failure", missing, 2, null, mode: SetupMode.Try72000);
    Scenario("recovery skips already healthy original", healthy, 0, null, mode: SetupMode.Try72000);
    Scenario("recovery skips existing alternative", stopped, 2, null, mode: SetupMode.Try72000, updated: failedEntry);
    Scenario("preflight skips healthy 72000", failedEntry, 0, null, mode: SetupMode.CheckInstall, updated: healthy, detail: "72000");
    Scenario("explicit recovery from Code 37", failedEntry, 0, 1, true, SetupMode.Try72000, updatedAfter: healthy, detail: "72000");
    Scenario("explicit recovery from orphaned service", stopped, 0, 0, true, SetupMode.Try72000, updatedAfter: healthy);
    Scenario("recovery cannot repeat after failure", stopped, 2, 1, true, SetupMode.Try72000, updatedAfter: failedEntry, detail: "72000");
    Scenario("other errors stay visible", broken, 2, null, mode: SetupMode.CheckInstall, detail: "问题码 31");
    var status = failedEntry with { Devices = [failedEntry.Devices[0] with { ProblemStatus = "0xC0000001" }] };
    Scenario("retain NTSTATUS when available", status, 2, null, mode: SetupMode.CheckInstall, offer: true, detail: "0xC0000001");
    if (new DdDrivers(healthy, healthy).UseUpdated || !new DdDrivers(failedEntry, healthy).UseUpdated)
        throw new Exception("DD 63340 / 72000 library preference");

    foreach (string name in DdPackage.Runtimes.Concat(DdPackage.Hashes.Keys.Where(k => k.StartsWith("drv/")).Select(k => k[4..])))
        File.WriteAllText(Path.Combine(temp.FullName, name), "mock");
    Scenario("hash mismatch", missing, 2, null, verifyForReal: true);
    CheckPlayerDataCleanup(temp);
    Console.WriteLine($"DDSetup mock checks passed ({number} scenarios).");
}
finally
{
    if (temp.Parent?.FullName.TrimEnd(Path.DirectorySeparatorChar) == Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar)
        && temp.Name.StartsWith("RocoPlayer-DDSetupChecks-", StringComparison.Ordinal))
        temp.Delete(true);
}

static void CheckPlayerDataCleanup(DirectoryInfo temp)
{
    var data = temp.CreateSubdirectory("自选数据目录");
    var downloads = data.CreateSubdirectory("online-scores");
    var session = data.CreateSubdirectory(Path.Combine("calibration", "20261125-235959-123"));
    string[] owned = [
        Path.Combine(data.FullName, "library.json"), Path.Combine(data.FullName, $"library.json.{Guid.NewGuid():N}.tmp"),
        Path.Combine(downloads.FullName, $"{Guid.NewGuid():D}-0123456789abcdef.mid"),
        Path.Combine(downloads.FullName, $"{Guid.NewGuid():N}.mid"),
        Path.Combine(session.FullName, "B.wav"), Path.Combine(session.FullName, "measurements.json")
    ];
    string[] personal = [Path.Combine(temp.FullName, "导入原件.mid"), Path.Combine(data.FullName, "library.json.bak"),
        Path.Combine(downloads.FullName, "手动保存.mid"), Path.Combine(session.FullName, "我的录音.wav")];
    foreach (string path in owned.Concat(personal)) File.WriteAllText(path, "keep");
    File.WriteAllText(owned[0], JsonSerializer.Serialize(new { version = 1, items = new[] { new { source = personal[0] } }, settings = new { } }));
    PlayerDataCleanup.Remove(data.FullName);
    PlayerDataCleanup.Remove(data.FullName);
    if (owned.Any(File.Exists) || personal.Any(p => !File.Exists(p)))
        throw new Exception("Uninstall must remove only player-owned files.");

    File.WriteAllText(owned[0], """{"items":["unrelated library"]}""");
    try { PlayerDataCleanup.Remove(data.FullName); throw new Exception("Unrelated library accepted."); }
    catch (InvalidDataException) { }
    if (!File.Exists(owned[0])) throw new Exception("Unrelated library deleted.");
}

sealed class FakeProcess(int? exitCode) : IVendorProcess
{
    public int Pid => 1;
    public int? WaitForExit(TimeSpan timeout) =>
        timeout == TimeSpan.FromSeconds(120) ? exitCode : throw new InvalidOperationException("wrong timeout");
    public void Dispose() { }
}
