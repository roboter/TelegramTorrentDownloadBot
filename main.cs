using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

class Program
{
    static DateTimeOffset _lastOnlineUtc = DateTimeOffset.UtcNow;
    static DateTimeOffset? _lastUpdateReceivedUtc;
    static DateTimeOffset? _downSinceUtc;
    static volatile bool _isDownForOneMinute;

    static async Task Main(string[] args)
    {
        LoadDotEnv();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var botToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");

        if (string.IsNullOrWhiteSpace(botToken))
        {
            Console.WriteLine("Missing TELEGRAM_BOT_TOKEN env variable");
            return;
        }

        var bot = new TelegramBotClient(botToken);

        var allowedUsersStr = Environment.GetEnvironmentVariable("ALLOWED_USERS") ?? "";
        var allowedUsers = new HashSet<long>(
            allowedUsersStr.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(id => id.Trim())
                .Where(id => long.TryParse(id, out _))
                .Select(id => long.Parse(id))
        );

        if (args.Length > 0 && (args[0] == "--notify" || args[0] == "-n"))
        {
            await SendCompletionNotification(bot, allowedUsers, args.Skip(1).ToArray());
            return;
        }

        var incomingFolderPath = Environment.GetEnvironmentVariable("INCOMING_FOLDER");
        var incomingFolder = !string.IsNullOrWhiteSpace(incomingFolderPath)
            ? ExpandPath(incomingFolderPath)
            : ExpandPath("~/Downloads");
        Directory.CreateDirectory(incomingFolder);

        using var cts = new CancellationTokenSource();

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates = Array.Empty<UpdateType>()
        };

        await bot.SetMyCommands(
            new[]
            {
                new BotCommand { Command = "start", Description = "Start torrent client (BiglyBT)" },
                new BotCommand { Command = "ip", Description = "Show device IP" },
                new BotCommand { Command = "url", Description = "Show Media Station X URL" },
                new BotCommand { Command = "version", Description = "Show bot version" },
                new BotCommand { Command = "app", Description = "Open Mini App widget" }
            },
            cancellationToken: cts.Token);

        bot.StartReceiving(
            updateHandler: (client, update, token) =>
                HandleUpdate(client, update, token, allowedUsers, incomingFolder),
            errorHandler: HandleError,
            receiverOptions: receiverOptions,
            cancellationToken: cts.Token
        );

        _ = MonitorInternetAsync(bot, cts.Token);
        _ = SendWelcomeOnBootAsync(bot, allowedUsers, cts.Token);

        Console.WriteLine("Bot is running...");
        Console.ReadLine();

        cts.Cancel();
    }

    static void LoadDotEnv()
    {
        var envFilePath = Path.Combine(Directory.GetCurrentDirectory(), ".env");
        if (!File.Exists(envFilePath))
            envFilePath = Path.Combine(AppContext.BaseDirectory, ".env");
        if (!File.Exists(envFilePath))
            return;

        foreach (var line in File.ReadAllLines(envFilePath))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("#") || !trimmed.Contains("="))
                continue;

            var parts = trimmed.Split('=', 2);
            var key = parts[0].Trim();
            var value = parts[1].Trim();

            // Remove surrounding quotes if present
            if (value.StartsWith("\"") && value.EndsWith("\"") && value.Length >= 2)
                value = value.Substring(1, value.Length - 2);
            else if (value.StartsWith("'") && value.EndsWith("'") && value.Length >= 2)
                value = value.Substring(1, value.Length - 2);

            // Set the environment variable (overrides existing ones)
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    static async Task HandleUpdate(
        ITelegramBotClient bot,
        Update update,
        CancellationToken cancellationToken,
        HashSet<long> allowedUsers,
        string incomingFolder)
    {
        try
        {
            _lastUpdateReceivedUtc = DateTimeOffset.UtcNow;
            _lastOnlineUtc = DateTimeOffset.UtcNow;
            _downSinceUtc = null;
            _isDownForOneMinute = false;

            Console.WriteLine($"Received update: id={update.Id}, type={update.Type}");

            if (update.Message == null)
            {
                Console.WriteLine("Ignored update: no message.");
                return;
            }

            Console.WriteLine(
                $"Received message: id={update.Message.MessageId}, chat={update.Message.Chat.Id}, chatType={update.Message.Chat.Type}");

            if (update.Message.From == null)
            {
                Console.WriteLine("Ignored message: no sender.");
                return;
            }

            // Only private chats
            if (update.Message.Chat.Type != ChatType.Private)
            {
                Console.WriteLine($"Ignored message: not a private chat ({update.Message.Chat.Type}).");
                return;
            }

            var userId = update.Message.From.Id;
            Console.WriteLine($"Message sender: id={userId}, username={update.Message.From.Username ?? "<none>"}");

            // BLOCK everyone else
            if (!allowedUsers.Contains(userId))
            {
                Console.WriteLine($"Blocked user: {userId}");
                return;
            }

            var chatId = update.Message.Chat.Id;
            var document = update.Message.Document;
            var text = update.Message.WebAppData?.Data ?? update.Message.Text;

            Console.WriteLine(
                $"Message payload: hasText={!string.IsNullOrWhiteSpace(text)}, hasDocument={document != null}");

            if (!string.IsNullOrWhiteSpace(text))
                Console.WriteLine($"Message text: {Shorten(text)}");

            if (document != null)
            {
                Console.WriteLine(
                    $"Document: fileName={document.FileName ?? "<none>"}, mimeType={document.MimeType ?? "<none>"}, fileId={Shorten(document.FileId)}");
            }

            // TORRENT FILE ATTACHMENT
            if (document != null)
            {
                Console.WriteLine("Parsing as Telegram document attachment.");

                var originalFileName = document.FileName ?? "";
                var isTorrentFile =
                    originalFileName.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(document.MimeType, "application/x-bittorrent", StringComparison.OrdinalIgnoreCase);

                if (!isTorrentFile)
                {
                    Console.WriteLine("Document rejected: not a .torrent file.");

                    await bot.SendMessage(
                        chatId,
                        "Send a .torrent file, magnet link, .torrent URL, or page URL",
                        cancellationToken: cancellationToken);

                    return;
                }

                var telegramFile = await bot.GetFile(document.FileId, cancellationToken);
                var fileName = GetSafeTorrentFileName(originalFileName);
                var path = Path.Combine(incomingFolder, fileName);
                path = GetUniquePath(path);

                Console.WriteLine($"Downloading Telegram document to: {path}");

                await using var stream = File.Create(path);
                await bot.DownloadFile(telegramFile, stream, cancellationToken);

                await bot.SendMessage(
                    chatId,
                    "✅ Torrent file saved",
                    cancellationToken: cancellationToken);

                return;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                Console.WriteLine("Ignored message: no supported text or document payload.");
                return;
            }

            if (text.Trim().Equals("/start", StringComparison.OrdinalIgnoreCase))
            {
                StartBiglyBt();
                await bot.SendMessage(
                    chatId,
                    "✅ BiglyBT started",
                    cancellationToken: cancellationToken);
                return;
            }

            if (text.Trim().Equals("/url", StringComparison.OrdinalIgnoreCase))
            {
                var baseUrl = $"http://{Environment.MachineName}.local:5000";
                await bot.SendMessage(
                    chatId,
                    $"<b>Media Station X</b>\n" +
                    $"Start Parameter: <code>{baseUrl}/msx/start.json</code>\n" +
                    $"Menu: <code>{baseUrl}/msx/menu.json</code>\n" +
                    $"Web UI: <code>{baseUrl}/</code>",
                    parseMode: Telegram.Bot.Types.Enums.ParseMode.Html,
                    cancellationToken: cancellationToken);
                return;
            }

            if (text.Trim().Equals("/ip", StringComparison.OrdinalIgnoreCase))
            {
                var ips = GetDeviceIps();
                var ipText = ips.Count > 0 ? string.Join("\n", ips.Select(ip => $"<code>{ip}</code>")) : "No non-loopback IPv4 found";
                await bot.SendMessage(
                    chatId,
                    $"<b>{Environment.MachineName}</b>\n{ipText}",
                    parseMode: Telegram.Bot.Types.Enums.ParseMode.Html,
                    cancellationToken: cancellationToken);
                return;
            }

            if (text.Trim().Equals("/version", StringComparison.OrdinalIgnoreCase))
            {
                var version = typeof(Program).Assembly.GetName().Version;
                var versionText = version != null ? $"{version.Major}.{version.Minor}" : "0.1";
                await bot.SendMessage(
                    chatId,
                    $"<b>TelegramTorrentDownloadBot</b>\nVersion: <code>{versionText}</code>",
                    parseMode: Telegram.Bot.Types.Enums.ParseMode.Html,
                    cancellationToken: cancellationToken);
                return;
            }

            if (text.Trim().Equals("/app", StringComparison.OrdinalIgnoreCase))
            {
                var version = typeof(Program).Assembly.GetName().Version;
                var versionText = version != null ? $"{version.Major}.{version.Minor}" : "0.9";
                var status = _isDownForOneMinute ? "red" : "green";
                var lastOnline = Uri.EscapeDataString(_lastOnlineUtc.ToString("O"));
                var lastUpdate = _lastUpdateReceivedUtc.HasValue
                    ? Uri.EscapeDataString(_lastUpdateReceivedUtc.Value.ToString("O"))
                    : "";
                var url = $"https://roboter.github.io/TelegramTorrentDownloadBot/?version={versionText}&status={status}&lastOnline={lastOnline}&lastUpdate={lastUpdate}";

                var keyboard = new Telegram.Bot.Types.ReplyMarkups.ReplyKeyboardMarkup(
                    Telegram.Bot.Types.ReplyMarkups.KeyboardButton.WithWebApp(
                        "Open Input Dialog",
                        new Telegram.Bot.Types.WebAppInfo { Url = url }))
                {
                    ResizeKeyboard = true,
                    OneTimeKeyboard = true
                };
                await bot.SendMessage(
                    chatId,
                    "Tap the button below to open the input dialog:",
                    replyMarkup: keyboard,
                    cancellationToken: cancellationToken);
                return;
            }

            // MAGNET LINK
            if (text.StartsWith("magnet:?"))
            {
                Console.WriteLine("Sending direct magnet link to BiglyBT.");

                await SendMagnetToBiglyBtAsync(text, cancellationToken);

                await bot.SendMessage(
                    chatId,
                    "✅ Magnet sent to BiglyBT",
                    cancellationToken: cancellationToken);

                return;
            }

            // TORRENT FILE URL
            if (text.EndsWith(".torrent"))
            {
                Console.WriteLine("Parsing as direct .torrent URL.");

                using var http = CreateHttpClient();

                var path = await DownloadTorrentFile(
                    http,
                    text,
                    incomingFolder,
                    cancellationToken);

                Console.WriteLine($"Saved torrent URL download to: {path}");

                await bot.SendMessage(
                    chatId,
                    "✅ Torrent file saved",
                    cancellationToken: cancellationToken);

                return;
            }

            // WEB PAGE WITH MAGNET OR TORRENT LINK
            if (Uri.TryCreate(text, UriKind.Absolute, out var pageUrl) &&
                (pageUrl.Scheme == Uri.UriSchemeHttp || pageUrl.Scheme == Uri.UriSchemeHttps))
            {
                Console.WriteLine("Parsing as web page URL.");

                using var http = CreateHttpClient();
                var saved = await TrySaveTorrentFromPage(
                    http,
                    text,
                    incomingFolder,
                    cancellationToken);

                if (saved)
                {
                    await bot.SendMessage(
                        chatId,
                        "✅ Torrent from page saved",
                        cancellationToken: cancellationToken);

                    return;
                }

                Console.WriteLine("Web page URL parsed, but no magnet or torrent was saved.");
            }
            else
            {
                Console.WriteLine("Text is not a supported magnet, .torrent URL, or web page URL.");
            }

            await bot.SendMessage(
                chatId,
                "Send a .torrent file, magnet link, .torrent URL, or page URL",
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
        }
    }

    static Task HandleError(
        ITelegramBotClient bot,
        Exception exception,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"Telegram error: {exception.Message}");
        return Task.CompletedTask;
    }

    static string ExpandPath(string path)
    {
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (path.StartsWith("~/"))
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                path[2..]);

        return path;
    }

    static async Task<bool> TrySaveTorrentFromPage(
        HttpClient http,
        string pageUrl,
        string incomingFolder,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"Fetching page: {pageUrl}");

        var html = await GetString(http, pageUrl, cancellationToken);
        var pageTitle = GetPageTitle(html);

        Console.WriteLine($"Page title: {pageTitle}");
        LogPageScrapeDebug(html, new Uri(pageUrl));

        var magnet = FindMagnetLink(html);
        if (!string.IsNullOrWhiteSpace(magnet))
        {
            Console.WriteLine($"Found magnet: {Shorten(magnet)}");

            await SendMagnetToBiglyBtAsync(magnet, cancellationToken);
            return true;
        }

        var torrentUrl = FindTorrentUrl(html, new Uri(pageUrl));
        if (torrentUrl == null)
        {
            Console.WriteLine("No magnet or torrent link found on page.");
            return false;
        }

        Console.WriteLine($"Found torrent URL: {torrentUrl}");

        var torrentPath = await DownloadTorrentFile(
            http,
            torrentUrl.ToString(),
            incomingFolder,
            cancellationToken,
            pageTitle);

        Console.WriteLine($"Saved torrent to: {torrentPath}");
        return true;
    }

    static HttpClient CreateHttpClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (compatible; TorrentBot/1.0; +https://example.local)");

        return http;
    }

    static async Task<string> GetString(
        HttpClient http,
        string url,
        CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
        var encoding = string.IsNullOrWhiteSpace(charset)
            ? Encoding.UTF8
            : Encoding.GetEncoding(charset);

        return encoding.GetString(data);
    }

    static string? FindMagnetLink(string html)
    {
        foreach (var content in GetDecodedVariants(html))
        {
            foreach (Match match in Regex.Matches(content, @"href\s*=\s*[""'](?<url>[^""']+)[""']", RegexOptions.IgnoreCase))
            {
                var url = DecodeLink(match.Groups["url"].Value);

                if (url.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
                    return NormalizeMagnet(url);
            }

            var textMatch = Regex.Match(content, @"magnet:\?[^\s""'<>\\]+", RegexOptions.IgnoreCase);
            if (textMatch.Success)
                return NormalizeMagnet(textMatch.Value);
        }

        return null;
    }

    static Uri? FindTorrentUrl(string html, Uri pageUrl)
    {
        foreach (var content in GetDecodedVariants(html))
        {
            foreach (Match match in Regex.Matches(content, @"href\s*=\s*[""'](?<url>[^""']+)[""']", RegexOptions.IgnoreCase))
            {
                var href = DecodeLink(match.Groups["url"].Value);

                if (!LooksLikeTorrentLink(href))
                    continue;

                if (Uri.TryCreate(pageUrl, href, out var torrentUrl))
                    return torrentUrl;
            }
        }

        return null;
    }

    static IEnumerable<string> GetDecodedVariants(string html)
    {
        yield return html;

        var htmlDecoded = WebUtility.HtmlDecode(html);
        if (htmlDecoded != html)
            yield return htmlDecoded;

        var urlDecoded = WebUtility.UrlDecode(htmlDecoded);
        if (urlDecoded != htmlDecoded)
            yield return urlDecoded;

        var slashDecoded = DecodeJavaScriptEscapes(urlDecoded);
        if (slashDecoded != urlDecoded)
            yield return slashDecoded;
    }

    static string DecodeLink(string value)
    {
        return DecodeJavaScriptEscapes(WebUtility.UrlDecode(WebUtility.HtmlDecode(value)));
    }

    static string DecodeJavaScriptEscapes(string value)
    {
        return value
            .Replace("\\u0026", "&")
            .Replace("\\/", "/")
            .Replace("\\:", ":")
            .Replace("\\?", "?")
            .Replace("\\&", "&")
            .Replace("\\=", "=");
    }

    static string NormalizeMagnet(string magnet)
    {
        magnet = DecodeLink(magnet).Trim();
        var end = magnet.IndexOfAny(new[] { '"', '\'', '<', '>', ' ', '\r', '\n', '\t' });

        if (end >= 0)
            magnet = magnet[..end];

        return magnet;
    }

    static void LogPageScrapeDebug(string html, Uri pageUrl)
    {
        var hrefs = new List<string>();
        var torrentCandidates = new List<string>();
        var magnetCandidates = new List<string>();

        foreach (var content in GetDecodedVariants(html))
        {
            foreach (Match match in Regex.Matches(content, @"href\s*=\s*[""'](?<url>[^""']+)[""']", RegexOptions.IgnoreCase))
            {
                var href = DecodeLink(match.Groups["url"].Value);
                hrefs.Add(href);

                if (href.Contains("magnet", StringComparison.OrdinalIgnoreCase))
                    magnetCandidates.Add(href);

                if (LooksLikeTorrentLink(href))
                    torrentCandidates.Add(href);
            }

            foreach (Match match in Regex.Matches(content, @"magnet:\?[^\s""'<>\\]+", RegexOptions.IgnoreCase))
                magnetCandidates.Add(NormalizeMagnet(match.Value));
        }

        Console.WriteLine($"Page bytes/chars: {Encoding.UTF8.GetByteCount(html)} bytes, {html.Length} chars");
        Console.WriteLine($"Found hrefs: {hrefs.Count}");
        Console.WriteLine($"Found magnet candidates: {magnetCandidates.Count}");
        LogCandidates("magnet candidate", magnetCandidates);
        Console.WriteLine($"Found torrent candidates: {torrentCandidates.Count}");
        LogCandidates("torrent candidate", torrentCandidates);

        if (torrentCandidates.Count > 0)
        {
            foreach (var candidate in torrentCandidates.GetRange(0, Math.Min(5, torrentCandidates.Count)))
            {
                if (Uri.TryCreate(pageUrl, candidate, out var absolute))
                    Console.WriteLine($"absolute torrent candidate: {absolute}");
            }
        }
    }

    static void LogCandidates(string label, List<string> candidates)
    {
        var seen = new HashSet<string>();
        var printed = 0;

        foreach (var candidate in candidates)
        {
            if (!seen.Add(candidate))
                continue;

            Console.WriteLine($"{label}: {Shorten(candidate)}");
            printed++;

            if (printed >= 5)
                return;
        }
    }

    static string Shorten(string value)
    {
        const int maxLength = 180;
        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    static bool LooksLikeTorrentLink(string href)
    {
        return href.Contains(".torrent", StringComparison.OrdinalIgnoreCase) ||
               href.Contains("download.php", StringComparison.OrdinalIgnoreCase) ||
               href.Contains("dl.php", StringComparison.OrdinalIgnoreCase);
    }

    static async Task<string> DownloadTorrentFile(
        HttpClient http,
        string url,
        string incomingFolder,
        CancellationToken cancellationToken,
        string? fallbackName = null)
    {
        using var response = await http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var fileName = GetTorrentFileName(url, response.Content.Headers.ContentDisposition, fallbackName);
        var path = GetUniquePath(Path.Combine(incomingFolder, fileName));

        await using var stream = File.Create(path);
        await response.Content.CopyToAsync(stream, cancellationToken);

        return path;
    }

    static string GetTorrentFileName(
        string url,
        ContentDispositionHeaderValue? contentDisposition,
        string? fallbackName)
    {
        var headerFileName = contentDisposition?.FileNameStar ?? contentDisposition?.FileName;
        var fileName = string.IsNullOrWhiteSpace(headerFileName)
            ? Path.GetFileName(new Uri(url).LocalPath)
            : headerFileName.Trim('"');

        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            fileName = GetSafeFileName(fallbackName, "torrent") + ".torrent";

        return GetSafeTorrentFileName(fileName);
    }

    static string GetPageTitle(string html)
    {
        var match = Regex.Match(html, @"<title[^>]*>(?<title>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var title = match.Success ? WebUtility.HtmlDecode(match.Groups["title"].Value) : "";

        title = Regex.Replace(title, @"\s+", " ").Trim();

        if (title.Contains("::"))
            title = title.Split("::")[0].Trim();

        return title;
    }

    static async Task MonitorInternetAsync(ITelegramBotClient bot, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(TimeSpan.FromSeconds(10));
                await bot.GetMe(probeCts.Token);

                _lastOnlineUtc = DateTimeOffset.UtcNow;
                _downSinceUtc = null;
                _isDownForOneMinute = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _downSinceUtc ??= DateTimeOffset.UtcNow;
                if (!_isDownForOneMinute && DateTimeOffset.UtcNow - _downSinceUtc.Value >= TimeSpan.FromMinutes(1))
                {
                    _isDownForOneMinute = true;
                    Console.WriteLine($"[Monitor] Internet/Telegram unreachable for >= 1 minute: {ex.Message}");
                }
            }
        }
    }

    static async Task SendWelcomeOnBootAsync(ITelegramBotClient bot, HashSet<long> allowedUsers, CancellationToken cancellationToken)
    {
        var version = typeof(Program).Assembly.GetName().Version;
        var versionText = version != null ? $"{version.Major}.{version.Minor}" : "0.12";
        var ips = GetDeviceIps();
        var ipText = ips.Count > 0 ? string.Join("\n", ips.Select(ip => $"<code>{ip}</code>")) : "No IPv4";
        var msg = $"<b>TelegramTorrentDownloadBot</b> v<code>{versionText}</code> started on <b>{Environment.MachineName}</b>\n{ipText}";

        foreach (var userId in allowedUsers)
        {
            try
            {
                await bot.SendMessage(
                    userId,
                    msg,
                    parseMode: Telegram.Bot.Types.Enums.ParseMode.Html,
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Boot] Failed to send welcome message to {userId}: {ex.Message}");
            }
        }
    }

    static List<string> GetDeviceIps()
    {
        var result = new List<string>();
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    result.Add($"{ni.Name}: {ua.Address}");
            }
        }
        return result;
    }

    static void StartBiglyBt()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/biglybt")
        {
            UseShellExecute = false
        };
        psi.Environment["DISPLAY"] = Environment.GetEnvironmentVariable("DISPLAY") ?? ":0";
        psi.Environment["XAUTHORITY"] = Environment.GetEnvironmentVariable("XAUTHORITY")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Xauthority");

        System.Diagnostics.Process.Start(psi);
        Console.WriteLine("Started BiglyBT.");
    }

    static async Task SendMagnetToBiglyBtAsync(string magnetUrl, CancellationToken cancellationToken)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/biglybt")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(magnetUrl);
        psi.Environment["DISPLAY"] = Environment.GetEnvironmentVariable("DISPLAY") ?? ":0";
        psi.Environment["XAUTHORITY"] = Environment.GetEnvironmentVariable("XAUTHORITY")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Xauthority");

        using var process = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start /usr/bin/biglybt.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // BiglyBT may stay open if it wasn't already running
        }

        Console.WriteLine("Magnet sent to BiglyBT.");
    }

    static string GetSafeFileName(string? fileName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return fallback;

        var normalized = fileName.Normalize(System.Text.NormalizationForm.FormKC);
        var invalidChars = new HashSet<char>(Path.GetInvalidFileNameChars());
        foreach (var c in new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
            invalidChars.Add(c);

        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            // Strip bidi overrides, zero-width chars, and control characters
            if (char.IsControl(ch) ||
                (ch >= '\u200B' && ch <= '\u200F') ||
                (ch >= '\u202A' && ch <= '\u202E') ||
                (ch >= '\u2066' && ch <= '\u2069') ||
                ch == '\uFEFF')
            {
                continue;
            }

            sb.Append(invalidChars.Contains(ch) ? '_' : ch);
        }

        var sanitized = sb.ToString();
        while (sanitized.Contains(".."))
            sanitized = sanitized.Replace("..", "_");

        sanitized = sanitized.Trim('.', ' ', '\t');

        if (string.IsNullOrWhiteSpace(sanitized))
            return fallback;

        // Avoid Windows reserved device names (e.g. if shared via SMB)
        var nameWithoutExt = Path.GetFileNameWithoutExtension(sanitized).ToUpperInvariant();
        if (nameWithoutExt is "CON" or "PRN" or "AUX" or "NUL" ||
            (nameWithoutExt.Length == 4 &&
             (nameWithoutExt.StartsWith("COM") || nameWithoutExt.StartsWith("LPT")) &&
             nameWithoutExt[3] >= '1' && nameWithoutExt[3] <= '9'))
        {
            sanitized = "_" + sanitized;
        }

        // Cap UTF-8 byte length so ext4 255-byte limit is never exceeded after adding extension/suffix
        const int maxUtf8Bytes = 180;
        if (System.Text.Encoding.UTF8.GetByteCount(sanitized) > maxUtf8Bytes)
        {
            var cut = sanitized.Length;
            while (cut > 0 && System.Text.Encoding.UTF8.GetByteCount(sanitized, 0, cut) > maxUtf8Bytes)
                cut--;
            sanitized = sanitized[..cut].TrimEnd('.', ' ', '_');
        }

        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    static string GetSafeTorrentFileName(string originalFileName)
    {
        var fileName = GetSafeFileName(originalFileName, $"{Guid.NewGuid()}.torrent");

        if (string.IsNullOrWhiteSpace(fileName))
            return $"{Guid.NewGuid()}.torrent";

        if (!fileName.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            fileName += ".torrent";

        return fileName;
    }

    static string GetUniquePath(string path)
    {
        if (!File.Exists(path))
            return path;

        var directory = Path.GetDirectoryName(path) ?? "";
        var fileName = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(directory, $"{fileName}-{i}{extension}");

            if (!File.Exists(candidate))
                return candidate;
        }
    }

    static async Task SendCompletionNotification(
        ITelegramBotClient bot,
        HashSet<long> allowedUsers,
        string[] notifyArgs)
    {
        if (allowedUsers.Count == 0)
        {
            Console.WriteLine("No ALLOWED_USERS configured to notify.");
            return;
        }

        var lines = new List<string>
        {
            notifyArgs.Length > 0 && !string.IsNullOrWhiteSpace(notifyArgs[0])
                ? $"✅ Download complete: {notifyArgs[0]}"
                : "✅ Download complete"
        };

        if (notifyArgs.Length > 1 && long.TryParse(notifyArgs[1], out var sizeBytes) && sizeBytes >= 0)
            lines.Add($"Size: {FormatBytes(sizeBytes)}");

        if (notifyArgs.Length > 2 && !string.IsNullOrWhiteSpace(notifyArgs[2]))
            lines.Add($"Path: {notifyArgs[2]}");

        var message = string.Join("\n", lines);

        foreach (var userId in allowedUsers)
        {
            try
            {
                await bot.SendMessage(userId, message);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to notify user {userId}: {ex.Message}");
            }
        }
    }

    static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0 ? $"{bytes} B" : $"{value:0.##} {units[unitIndex]}";
    }
}