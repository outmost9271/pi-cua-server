using DeepSeek.Cua.Windows;
using PiCua;
using System.Security.Principal;

Console.OutputEncoding = System.Text.Encoding.UTF8;
try
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || !Environment.UserInteractive)
        throw new InvalidOperationException("需要 Windows 10 19041 以上的交互式桌面");
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new InvalidOperationException("请在目标用户的交互式桌面中以管理员身份启动");
    var config = ServerConfig.Load();
    Console.WriteLine("Pi CUA：持有密钥的客户端可以操作本机桌面。仅在可信私网内运行。关闭窗口或按 Ctrl+C 可停止。");
    await using var mta = new MtaDispatcher();
    await using var sta = new StaDispatcher();
    await using var input = new StaDispatcher("pi-cua-input");
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await mta.Invoke(() => true, startup.Token);
    await sta.Invoke(() => { }, startup.Token);
    var activity = new WindowActivity(DesktopActivity.GetTickCount64);
    var observation = await input.Invoke(_ => new DesktopActivity(activity), startup.Token);
    await using var executor = new DesktopExecutor(mta, sta, observation, input, activity);
    await CuaHost.Run(config, () => new WindowsSession(executor));
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"启动或运行失败：{e.GetType().Name}: {e.Message}");
    return 1;
}
