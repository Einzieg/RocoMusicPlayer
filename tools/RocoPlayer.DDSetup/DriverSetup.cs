using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RocoPlayer.Playback;

namespace RocoPlayer.DDSetup;

internal interface IVendorProcess : IDisposable
{
    int Pid { get; }
    int? WaitForExit(TimeSpan timeout);
}

internal enum SetupMode { Install, Inspect, CheckInstall, Try72000 }

internal sealed record SetupResult(int Code, string Reason, string Message, bool Offer72000 = false);

internal sealed class DriverSetup(Func<DdDrivers> inspect, Func<string, string, IVendorProcess> launch,
    Func<string, string, Dictionary<string, string>> verify, Action<TimeSpan> sleep)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static Dictionary<string, string> VerifyFiles(string driver, string prefix)
    {
        var result = new Dictionary<string, string>();
        foreach (string name in DdPackage.Runtimes.Concat(DdPackage.Hashes.Keys
                     .Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).Select(path => path[prefix.Length..])))
        {
            using var file = File.OpenRead(Path.Combine(driver, name));
            string hash = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
            if (DdPackage.Hashes.TryGetValue(prefix + name, out var expected) && hash != expected)
                throw new InvalidDataException($"厂商文件校验不匹配：{name}");
            result[name] = hash;
        }
        return result;
    }

    public SetupResult Run(string driver, string logs, SetupMode mode)
    {
        Directory.CreateDirectory(logs);
        var session = $"{DateTime.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}";
        string events = Path.Combine(logs, $"dd-{session}.jsonl");
        string vendorLog = Path.Combine(logs, $"dd-{session}-vendor.log");
        string pending = Path.Combine(logs, "dd-install-pending.json");
        void Record(string action, object fields)
        {
            var entry = JsonSerializer.SerializeToNode(fields, Json)!.AsObject();
            entry["time"] = DateTimeOffset.UtcNow;
            entry["event"] = action;
            File.AppendAllText(events, entry.ToJsonString() + Environment.NewLine, new UTF8Encoding(false));
        }
        void Snapshot(string action, DdDrivers drivers, int attempt)
        {
            // Keep the original top-level fields readable by previous log consumers.
            var value = drivers.Original;
            Record(action, new
            {
                attempt, value.Service.Registered, value.Service.State, value.Service.Win32Exit,
                value.Service.ServiceExit, value.Devices, ddhid72000 = drivers.Updated
            });
        }
        SetupResult Finish(int code, string reason, string message, bool offer72000 = false)
        {
            Record("result", new { code, reason, message, offer72000 });
            return new(code, reason, message, offer72000);
        }
        SetupResult Ready(DdDrivers state) => Finish(0, "service_and_pnp_ready_not_input_tested", state.Description);

        try
        {
            Record("start", new { driver_directory = driver, vendor_log = vendorLog, mode = mode.ToString(), windows = Environment.OSVersion.VersionString });
            using var exclusive = mode is SetupMode.Inspect or SetupMode.CheckInstall ? null : new FileStream(Path.Combine(logs, "dd-install.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var before = inspect();
            Snapshot("before", before, 0);
            if (mode == SetupMode.Inspect) return Finish(before.Healthy ? 0 : 2, "read_only_inspection", before.Description);
            if (before.Healthy) return Ready(before);
            if (File.Exists(pending)) return Finish(2, "previous_install_pending",
                "DD 上次安装尚未确认完成。请重启 Windows 后在「应用设置」查看 DD 只读诊断。");
            bool updated = mode == SetupMode.Try72000;
            if (updated && !before.CanTry72000)
                return Finish(2, "recovery_conditions_changed", "DD 设备状态已变化，已取消尝试安装 72000。" + before.Description);
            if (!updated && !before.Missing)
                return Finish(2, "existing_driver_unhealthy_reinstallation_skipped", before.Description, before.CanTry72000);
            if (mode == SetupMode.CheckInstall) return Finish(3, "driver_missing", "未检测到 DD 驱动，将安装随附的 63340 驱动。");
            string prefix = updated ? DdPackage.UpdatedFolder : DdPackage.OriginalFolder;
            Record("files", new { sha256 = verify(driver, prefix) });

            // A crash or timeout after launch must leave enough state to prevent a second install.
            File.WriteAllText(pending, JsonSerializer.Serialize(new { log = events, state = "launching" }));
            IVendorProcess process;
            try { process = launch(driver, vendorLog); }
            catch { File.Delete(pending); throw; }
            int? exit;
            using (process)
            {
                File.WriteAllText(pending, JsonSerializer.Serialize(new { pid = process.Pid, log = events }));
                Record("vendor_started", new { pid = process.Pid });
                exit = process.WaitForExit(TimeSpan.FromSeconds(120));
                if (exit == null) return Finish(3010, "vendor_timeout_do_not_rerun_restart_and_review",
                    "DD 安装超时，请保存工作并重启 Windows，随后查看 DD 只读诊断。");
            }
            File.Delete(pending);
            Record("vendor_exit", new { code = exit });
            if (exit == 3010)
                return Finish(3010, "vendor_requested_restart", "DD 安装程序要求重启。请保存工作并重启 Windows 后检查驱动状态。");

            // ddc.exe can return 1 while reporting success. Wait for the actual service and PnP device.
            DdDrivers after = before;
            int retries = exit is 0 or 1 ? 10 : 0;
            for (int attempt = 0; attempt <= retries; attempt++)
            {
                if (attempt > 0) sleep(TimeSpan.FromSeconds(1));
                after = inspect();
                Snapshot("after", after, attempt);
                if (after.Healthy) return Ready(after);
            }
            var target = updated ? after.Updated : after.Original;
            string message = target.Describe(updated ? "DD 72000" : "DD 63340");
            return Finish(2, "service_or_pnp_not_ready_after_install", $"{message}安装程序返回 {exit}。",
                !updated && after.CanTry72000);
        }
        catch (FileNotFoundException ex)
        {
            return Finish(2, $"missing_file: {ex.FileName}", "DD 安装文件缺失，请重新获取完整安装包。");
        }
        catch (Exception ex)
        {
            Record("exception", new { type = ex.GetType().Name, message = ex.Message });
            return Finish(2, "setup_or_state_query_failed", "DD 检查或安装失败，请在「应用设置」查看 DD 只读诊断。");
        }
    }
}
