using System;
using System.Collections.Generic;
using Windows.Storage;
using Windows.System.UserProfile;

namespace WinUIMusicPlayer.Services;

internal static class ApplicationLanguagePreference
{
    private const string SettingsKey = "ApplicationLanguage";
    // 第 0 项代表跟随系统。只持久化语言标签，调整菜单顺序不影响已保存的选择。
    private static readonly (string Tag, string Name)[] Options =
    [
        ("", ""), ("zh-CN", "简体中文"), ("en", "English"), ("de", "Deutsch"),
        ("es", "Español"), ("ja", "日本語"), ("ru", "Русский"), ("tr", "Türkçe")
    ];

    internal static int ReadIndex()
    {
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue(SettingsKey, out var value) && value is string tag)
        {
            for (int i = 1; i < Options.Length; i++)
                if (string.Equals(Options[i].Tag, tag, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return 0;
    }

    internal static void SaveIndex(int index)
    {
        var values = ApplicationData.Current.LocalSettings.Values;
        if (index == 0) values.Remove(SettingsKey);
        else values[SettingsKey] = Options[index].Tag;
    }

    internal static string[] CreateDisplayNames(string systemLanguageLabel)
    {
        var names = new string[Options.Length];
        names[0] = systemLanguageLabel;
        for (int i = 1; i < names.Length; i++) names[i] = Options[i].Name;
        return names;
    }

    internal static string Resolve(int selectedIndex, IReadOnlyList<string>? systemLanguages = null)
    {
        if (selectedIndex > 0 && selectedIndex < Options.Length) return Options[selectedIndex].Tag;
        foreach (var tag in systemLanguages ?? GlobalizationPreferences.Languages)
        {
            var language = PrimarySubtag(tag);
            for (int i = 1; i < Options.Length; i++)
            {
                if (language.Equals(PrimarySubtag(Options[i].Tag), StringComparison.OrdinalIgnoreCase))
                    return Options[i].Tag;
            }
        }
        return "en";
    }

    // 按完整的 BCP-47 主语言子标签匹配，地区和脚本变体共用现有翻译。
    private static ReadOnlySpan<char> PrimarySubtag(ReadOnlySpan<char> tag)
    {
        int separator = tag.IndexOf('-');
        return separator < 0 ? tag : tag[..separator];
    }
}
