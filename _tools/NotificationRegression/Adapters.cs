// Tests exercise the shipping gateway and save boundary without posting to the real notification center.
namespace Microsoft.Windows.AppNotifications
{
    public sealed class AppNotification(string payload)
    {
        public string Payload { get; } = payload;
        public string Tag { get; set; } = "";
        public string Group { get; set; } = "";
    }

    public sealed class AppNotificationActivatedEventArgs;

    public sealed class AppNotificationManager
    {
        public static AppNotificationManager Default { get; } = new();
        public static bool IsSupported() => Default.Supported;

        public List<AppNotification> Sent { get; } = new();
        public bool Supported { get; set; } = true;
        public bool Fail { get; set; }
        public Action? BeforeShow { get; set; }
        public int Registrations { get; private set; }
        public int Unregistrations { get; private set; }
        public bool Registered { get; private set; }
        public event Action<AppNotificationManager, AppNotificationActivatedEventArgs>? NotificationInvoked;

        public void Register()
        {
            if (Registered) throw new InvalidOperationException("Already registered");
            Registrations++;
            Registered = true;
        }

        public void Unregister()
        {
            if (!Registered) throw new InvalidOperationException("Already unregistered");
            Registered = false;
            Unregistrations++;
        }

        public void Invoke() => NotificationInvoked?.Invoke(this, new AppNotificationActivatedEventArgs());

        public void Show(AppNotification notification)
        {
            if (!Registered) throw new InvalidOperationException("Register before Show");
            BeforeShow?.Invoke();
            if (Fail) throw new InvalidOperationException("OS notification delivery unavailable");
            Sent.Add(notification);
        }
    }
}

namespace Microsoft.Windows.AppNotifications.Builder
{
    using System.Xml.Linq;

    public sealed class AppNotificationBuilder
    {
        private readonly XElement _payload = new("toast");

        public AppNotificationBuilder AddText(string text)
        {
            _payload.Add(new XElement("text", text));
            return this;
        }

        public AppNotification BuildNotification() => new(_payload.ToString());
    }
}

namespace WinUIMusicPlayer.Model
{
    public sealed record FavoriteM3u8ExportResult(int Written, int Skipped);
}

namespace WinUIMusicPlayer.Utils
{
    using System.Xml.Linq;

    internal static class ToolUtils
    {
        private static readonly Dictionary<string, string> Resources =
            XDocument.Load(Path.Combine(AppContext.BaseDirectory, "NotificationResources.resw"))
                .Root!.Elements("data").ToDictionary(row => row.Attribute("name")!.Value, row => row.Element("value")!.Value);

        public static string GetString(string key) => Resources[key];
    }
}
