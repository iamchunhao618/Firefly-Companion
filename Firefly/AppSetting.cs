using Microsoft.Win32;
using System;
using System.Reflection;

namespace Firefly;

internal static class AppSetting
{


    public static string AppVersion { get; private set; }

    public static Guid SessionId { get; private set; }


    static AppSetting()
    {
        AppVersion = typeof(AppSetting).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        SessionId = Guid.CreateVersion7();
    }




    public static bool Live2dWindowTeachingTipDismissed
    {
        get => GetValue(nameof(Live2dWindowTeachingTipDismissed), 0) is 1;
        set => SetValue(nameof(Live2dWindowTeachingTipDismissed), value ? 1 : 0);
    }






    private static object? GetValue(string key, object? defaultValue = default)
    {
        return Registry.GetValue(@"HKEY_CURRENT_USER\Software\FireflyCompanion", key, defaultValue);
    }


    private static void SetValue(string key, object value)
    {
        Registry.SetValue(@"HKEY_CURRENT_USER\Software\FireflyCompanion", key, value);
    }


}
