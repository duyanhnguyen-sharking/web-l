using System.Net;

namespace SmartCampus.Core.Engines;

/// <summary>
/// Normalizes domain names, extracts human-readable root sites (with Vietnamese &amp; common 2-level TLDs),
/// classifies well-known web platforms/CDNs, and identifies OS/telemetry background noise domains.
/// </summary>
public static class DomainClassifier
{
    private static readonly HashSet<string> TwoLevelPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.vn", "edu.vn", "gov.vn", "org.vn", "net.vn", "info.vn", "biz.vn", "int.vn", "ac.vn", "pro.vn",
        "co.uk", "org.uk", "ac.uk", "gov.uk",
        "com.au", "net.au", "org.au", "edu.au",
        "co.jp", "ne.jp", "or.jp", "ac.jp",
        "com.sg", "com.tw", "com.cn", "com.hk", "co.kr", "com.br", "co.th", "com.my"
    };

    private static readonly (string Suffix, string Label)[] KnownServices =
    [
        ("youtube.com", "YouTube"),
        ("youtu.be", "YouTube"),
        ("googlevideo.com", "YouTube"),
        ("ytimg.com", "YouTube"),
        ("facebook.com", "Facebook"),
        ("fbcdn.net", "Facebook"),
        ("fb.com", "Facebook"),
        ("messenger.com", "Messenger"),
        ("instagram.com", "Instagram"),
        ("cdninstagram.com", "Instagram"),
        ("tiktok.com", "TikTok"),
        ("tiktokv.com", "TikTok"),
        ("tiktokcdn.com", "TikTok"),
        ("tiktokcdn-us.com", "TikTok"),
        ("zalo.me", "Zalo"),
        ("zaloapp.com", "Zalo"),
        ("zadn.vn", "Zalo"),
        ("zdn.vn", "Zalo / Zing"),
        ("chatgpt.com", "ChatGPT"),
        ("openai.com", "OpenAI"),
        ("oaistatic.com", "ChatGPT"),
        ("claude.ai", "Claude AI"),
        ("anthropic.com", "Claude AI"),
        ("gemini.google.com", "Google Gemini"),
        ("mail.google.com", "Gmail"),
        ("drive.google.com", "Google Drive"),
        ("docs.google.com", "Google Docs"),
        ("meet.google.com", "Google Meet"),
        ("maps.google.com", "Google Maps"),
        ("maps.googleapis.com", "Google Maps"),
        ("mobilemaps.googleapis.com", "Google Maps"),
        ("mobilemaps-pa-gz.googleapis.com", "Google Maps"),
        ("google.com", "Google"),
        ("google.com.vn", "Google"),
        ("github.com", "GitHub"),
        ("githubusercontent.com", "GitHub"),
        ("gitlab.com", "GitLab"),
        ("stackoverflow.com", "Stack Overflow"),
        ("netflix.com", "Netflix"),
        ("nflxvideo.net", "Netflix"),
        ("spotify.com", "Spotify"),
        ("scdn.co", "Spotify"),
        ("discord.com", "Discord"),
        ("discordapp.com", "Discord"),
        ("discord.gg", "Discord"),
        ("telegram.org", "Telegram"),
        ("t.me", "Telegram"),
        ("whatsapp.net", "WhatsApp"),
        ("whatsapp.com", "WhatsApp"),
        ("zoom.us", "Zoom"),
        ("teams.microsoft.com", "Microsoft Teams"),
        ("teams.live.com", "Microsoft Teams"),
        ("office.com", "Microsoft 365"),
        ("sharepoint.com", "SharePoint"),
        ("onedrive.live.com", "OneDrive"),
        ("outlook.live.com", "Outlook"),
        ("outlook.office365.com", "Outlook"),
        ("shopee.vn", "Shopee"),
        ("shp.ee", "Shopee"),
        ("lazada.vn", "Lazada"),
        ("tiki.vn", "Tiki"),
        ("vnexpress.net", "VnExpress"),
        ("dantri.com.vn", "Dân trí"),
        ("tuoitre.vn", "Tuổi Trẻ"),
        ("thanhnien.vn", "Thanh Niên"),
        ("vietnamnet.vn", "VietNamNet"),
        ("kenh14.vn", "Kenh14"),
        ("baomoi.com", "Báo Mới"),
        ("cafef.vn", "CafeF"),
        ("24h.com.vn", "24h"),
        ("zingnews.vn", "Znews"),
        ("znews.vn", "Znews"),
        ("wikipedia.org", "Wikipedia"),
        ("reddit.com", "Reddit"),
        ("redd.it", "Reddit"),
        ("x.com", "X (Twitter)"),
        ("twitter.com", "X (Twitter)"),
        ("twimg.com", "X (Twitter)"),
        ("linkedin.com", "LinkedIn"),
        ("twitch.tv", "Twitch"),
        ("steampowered.com", "Steam"),
        ("steamcommunity.com", "Steam"),
        ("roblox.com", "Roblox"),
        ("rbxcdn.com", "Roblox"),
        ("garena.vn", "Garena"),
        ("garena.com", "Garena"),
        ("riotgames.com", "Riot Games"),
        ("canva.com", "Canva"),
        ("figma.com", "Figma"),
        ("notion.so", "Notion"),
        ("apple.com", "Apple"),
        ("icloud.com", "iCloud"),
        ("microsoft.com", "Microsoft"),
        ("bing.com", "Bing"),
        ("amazon.com", "Amazon"),
        ("pinterest.com", "Pinterest")
    ];

    private static readonly string[] NoiseExactOrSuffix =
    [
        ".arpa",
        ".local",
        ".lan",
        ".home",
        ".mshome.net",
        ".localdomain",
        ".internal",
        "localhost",
        "wpad",
        "isatap",
        "msftconnecttest.com",
        "msftncsi.com",
        "connectivitycheck.gstatic.com",
        "connectivitycheck.android.com",
        "clients3.google.com",
        "clients2.google.com",
        "clients4.google.com",
        "captive.apple.com",
        "detectportal.firefox.com",
        "networkcheck.kde.org",
        "time.windows.com",
        "time.apple.com",
        "time.cloudflare.com",
        "time.google.com",
        "pool.ntp.org",
        "ctldl.windowsupdate.com",
        "windowsupdate.com",
        "update.microsoft.com",
        "download.windowsupdate.com",
        "settings-win.data.microsoft.com",
        "vortex.data.microsoft.com",
        "events.data.microsoft.com",
        "self.events.data.microsoft.com",
        "browser.events.data.msn.com",
        "watson.telemetry.microsoft.com",
        "pipe.aria.microsoft.com",
        "edge.microsoft.com",
        "config.edge.skype.com",
        "update.googleapis.com",
        "safebrowsing.googleapis.com",
        "clientservices.googleapis.com",
        "optimizationguide-pa.googleapis.com",
        "content-autofill.googleapis.com",
        "firebaselogging-pa.googleapis.com",
        "app-measurement.com",
        "crashlytics.com",
        "doubleclick.net",
        "googlesyndication.com",
        "googleadservices.com",
        "google-analytics.com",
        "googletagmanager.com",
        "adservice.google.com",
        "dns.google",
        "cloudflare-dns.com",
        "doh.opendns.com",
        "digicert.com",
        "letsencrypt.org",
        "sectigo.com",
        "globalsign.com",
        "pki.goog",
        "lencr.org",
        "push.services.mozilla.com",
        "incoming.telemetry.mozilla.org",
        "mask.icloud.com",
        "mask-h2.icloud.com",
        "mask.apple-dns.net",
        "apple-dns.net",
        "doh.dns.apple.com",
        "doh-dns-apple-com.v.aaplimg.com",
        "aaplimg.com",
        "use-application-dns.net",
        "app-analytics-services.com",
        "metrics.icloud.com",
        "xp.apple.com",
        "bag.itunes.apple.com",
        "mesu.apple.com",
        "ls.apple.com",
        "gsp-ssl.ls.apple.com",
        "gspe1-ssl.ls.apple.com",
        "gs-loc.apple.com",
        "gateway.icloud.com",
        "configuration.apple.com",
        "init.ess.apple.com",
        "1e100.net",
        "akamai.net",
        "akamaiedge.net",
        "akamaized.net",
        "akadns.net",
        "edgekey.net",
        "edgesuite.net",
        "trafficmanager.net",
        "azureedge.net",
        "cloudfront.net",
        "fastly.net"
    ];

    /// <summary>
    /// Official enterprise DNS canary / encrypted-DNS discovery domains documented by Apple, Mozilla, and IETF RFC 9462.
    /// Returning NXDOMAIN instructs managed-network clients (iOS/macOS/Firefox) to respect local campus DNS.
    /// </summary>
    private static readonly string[] EnterpriseDnsCanaryDomains =
    [
        "mask.icloud.com",
        "mask-h2.icloud.com",
        "mask.apple-dns.net",
        "doh.dns.apple.com",
        "doh-dns-apple-com.v.aaplimg.com",
        "use-application-dns.net",
        "_dns.resolver.arpa"
    ];

    private static readonly string[] NoisePrefixTokens =
    [
        "ocsp.", "crl.", "telemetry.", "metrics.", "beacon.", "analytics.", "pixel.", "ad.", "ads.", "adservice.",
        "tracker.", "tracking.", "log.", "logs.", "logging.", "crash.", "stats.", "sentry.", "push.", "notify.",
        "connectivity.", "captive.", "wpad."
    ];

    public static string NormalizeDomain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim().TrimEnd('.').ToLowerInvariant();
        if (s.Length == 0 || s.Length > 255) return string.Empty;
        if (IPAddress.TryParse(s, out _)) return string.Empty;
        if (s.Contains(' ') || s.Contains('/') || s.Contains(':')) return string.Empty;
        return s;
    }

    public static string ExtractSiteName(string normalizedDomain)
    {
        var d = NormalizeDomain(normalizedDomain);
        if (string.IsNullOrEmpty(d)) return string.Empty;

        var parts = d.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return d;

        var lastTwo = $"{parts[^2]}.{parts[^1]}";
        if (TwoLevelPublicSuffixes.Contains(lastTwo) && parts.Length >= 3)
        {
            return $"{parts[^3]}.{lastTwo}";
        }

        return lastTwo;
    }

    public static string? ClassifyServiceLabel(string normalizedDomain)
    {
        var d = NormalizeDomain(normalizedDomain);
        if (string.IsNullOrEmpty(d)) return null;

        foreach (var (suffix, label) in KnownServices)
        {
            if (d.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                || d.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
            {
                return label;
            }
        }

        return null;
    }

    public static string GetDisplayLabel(string normalizedDomain) =>
        ClassifyServiceLabel(normalizedDomain) ?? ExtractSiteName(normalizedDomain);

    public static bool IsEnterpriseDnsCanaryDomain(string? rawDomain)
    {
        var d = NormalizeDomain(rawDomain);
        if (string.IsNullOrEmpty(d)) return false;

        foreach (var canary in EnterpriseDnsCanaryDomains)
        {
            if (d.Equals(canary, StringComparison.OrdinalIgnoreCase)
                || d.EndsWith("." + canary, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsNoiseDomain(string normalizedDomain)
    {
        var d = NormalizeDomain(normalizedDomain);
        if (string.IsNullOrEmpty(d)) return true;

        // Single-label local hostnames (no dot)
        if (!d.Contains('.')) return true;

        // Underscore DNS-SD / SRV service records (_tcp, _udp, _dns)
        if (d.StartsWith('_') || d.Contains("._", StringComparison.Ordinal)) return true;

        foreach (var prefix in NoisePrefixTokens)
        {
            if (d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        foreach (var suffix in NoiseExactOrSuffix)
        {
            if (suffix.StartsWith('.'))
            {
                if (d.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (d.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                     || d.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

