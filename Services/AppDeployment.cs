using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Windows.Storage;
using Windows.ApplicationModel;

namespace WinUIMusicPlayer.Services;

internal static class AppDeployment
{
    internal static Package? CurrentPackage { get; } = FindCurrentPackage();

    // MSIX 继续使用原包的数据。直接运行 EXE 时，发布者和产品名确定独立且跨版本稳定的存储。
    internal static ApplicationData LocalData { get; } = CurrentPackage is null
        ? ApplicationData.GetForUnpackaged("SennpaiStudio", "OriginalSoundPlayer")
        : ApplicationData.GetDefault();

    // 非打包版首次启动时只有 LocalPath，打开 LocalFolder 前目录可能尚未创建。
    internal static string LocalDirectory { get; } = Directory.CreateDirectory(LocalData.LocalPath).FullName;

    internal static string Version
    {
        get
        {
            if (CurrentPackage is null) return typeof(AppDeployment).Assembly.GetName().Version!.ToString();
            var version = CurrentPackage.Id.Version;
            return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
        }
    }

    private static Package? FindCurrentPackage()
    {
        // 只查询所需长度。无包标识是正常启动模式，不触发首次机会异常。
        const int noPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE
        const int insufficientBuffer = 122; // ERROR_INSUFFICIENT_BUFFER
        uint length = 0;
        return GetCurrentPackageFullName(ref length, 0) switch
        {
            noPackage => null,
            insufficientBuffer => Package.Current,
            int error => throw new Win32Exception(error)
        };
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint length, nint packageFullName);
}
