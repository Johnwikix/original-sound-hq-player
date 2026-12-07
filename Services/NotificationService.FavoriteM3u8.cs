using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public sealed partial class NotificationService
{
    internal async Task<FavoriteM3u8ExportResult> CompleteFavoriteExportAsync(string path,
        Func<Task<FavoriteM3u8ExportResult>> save)
    {
        var result = await save().ConfigureAwait(false);
        if (result.Written <= 0) return result;

        try
        {
            string fileName = FormatFavoriteExportFileName(path);
            string messageKey = result.Skipped > 0 ? "FavoriteM3u8ExportNotificationPartialBody" : "FavoriteM3u8ExportNotificationBody";
            string body = string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString(messageKey),
                fileName, result.Written, result.Skipped);
            // Unlike recurring failures, each confirmed export is a separate user operation.
            SendNotification(ToolUtils.GetString("FavoriteM3u8ExportDone"), body, Guid.NewGuid().ToString("N"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Favorites were saved but the system notification could not be prepared");
        }

        return result;
    }

    private static string FormatFavoriteExportFileName(string path)
    {
        string name = Path.GetFileName(path);
        // AppNotificationBuilder escapes XML markup. Strip invalid XML characters and bound the visible name.
        Span<char> display = stackalloc char[96];
        int length = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || (rune.Value & 0xffff) is 0xfffe or 0xffff) continue;
            if (length + rune.Utf16SequenceLength >= display.Length)
            {
                display[length++] = '…';
                break;
            }
            length += rune.EncodeToUtf16(display[length..]);
        }

        return length == 0 ? ToolUtils.GetString("M3u8FileType") : new string(display[..length]);
    }
}
