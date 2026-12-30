using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System.IO;
using System.Runtime.InteropServices;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        ConfigureNativeLibraries();
        AppPaths.Initialize(args);
        if (!AppPaths.ValidatePackageSmoke(out var error))
        {
            System.Diagnostics.Trace.TraceError(error);
            return 1;
        }
        var singleInstance = new SingleInstanceManager(AppPaths.DataRoot);
        if (!singleInstance.TryAcquirePrimary())
        {
            if (AppPaths.Options.SmokePackage)
            {
                System.Diagnostics.Trace.TraceError("包验证目录已被另一实例使用。");
                return 1;
            }
            // 已有实例在后台驻留：只通过命名管道转发参数并立即退出，实现瞬时唤起。
            singleInstance.SendActivation(args);
            return 0;
        }

        App.PrimaryInstance = singleInstance;
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }
        finally
        {
            singleInstance.Dispose();
        }
        return Environment.ExitCode;
    }

    private static void ConfigureNativeLibraries()
    {
        var runtime = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var root = AppPaths.ExecutableDirectory(Environment.ProcessPath, runtime);
        if (string.Equals(root, runtime, StringComparison.OrdinalIgnoreCase)) return;

        // 用随包运行库目录取代当前工作目录，供 WinUI 与 mpv 的间接依赖使用。
        if (!NativeMethods.SetDllDirectoryW(runtime))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
}
