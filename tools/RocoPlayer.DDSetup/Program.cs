using RocoPlayer.DDSetup;
using RocoPlayer.Playback;

try
{
    if (args is ["--remove-player-data", var directory, var runtimeLogs])
    {
        PlayerDataCleanup.Remove(directory);
        PlayerDataCleanup.RemoveRuntimeLogs(runtimeLogs);
        return 0;
    }
    string? driver = null, logs = null;
    var mode = SetupMode.Install;
    bool wizard = false;
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--dd-setup": break;
            case "--wizard": wizard = true; break;
            case "--inspect-only" when mode == SetupMode.Install: mode = SetupMode.Inspect; break;
            case "--check-install" when mode == SetupMode.Install: mode = SetupMode.CheckInstall; break;
            case "--try-72000" when mode == SetupMode.Install: mode = SetupMode.Try72000; break;
            case "--driver-dir" when i + 1 < args.Length: driver = Path.GetFullPath(args[++i]); break;
            case "--log-dir" when i + 1 < args.Length: logs = Path.GetFullPath(args[++i]); break;
            default: throw new ArgumentException($"未知参数或缺少值：{args[i]}");
        }
    }
    if (driver is null || logs is null)
        throw new ArgumentException("用法：RocoPlayer.DDSetup --driver-dir <驱动目录> --log-dir <日志目录> [--inspect-only | --check-install]");
    var setup = new DriverSetup(DdDeviceInspector.Inspect, VendorProcess.Start, DriverSetup.VerifyFiles, Thread.Sleep);
    var result = setup.Run(driver, logs, mode);
    if (wizard)
    {
        // The Unicode nsExec plugin reads UTF-16LE from the helper's output pipe.
        Console.OutputEncoding = System.Text.Encoding.Unicode;
        Console.Write(result.Message);
        return result.Offer72000 ? 4 : result.Code;
    }
    Console.WriteLine($"DD setup: {result.Reason}. {result.Message} Log directory: {logs}");
    return result.Code;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
