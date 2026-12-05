using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using GHelper.Linux.I18n;
using GHelper.Linux.Platform.Linux;

namespace GHelper.Linux.UI.Views;

/// <summary>
/// BIOS and Driver Updates window - Linux port of G-Helper's Updates form.
/// Queries ASUS ROG support API for BIOS and driver updates,
/// compares versions, shows download links.
/// 
/// API URLs:
///   BIOS:    https://rog.asus.com/support/webapi/product/GetPDBIOS?website=global&model={model}&cpu={model}&systemCode=rog
///   Drivers: https://rog.asus.com/support/webapi/product/GetPDDrivers?website=global&model={model}&cpu={model}&osid=52&systemCode=rog
/// 
/// Model comes from DMI BIOS version string split on ".": first part is model, second is BIOS version.
/// </summary>
public partial class UpdatesWindow : Window
{
    private static readonly IBrush ColorGreen = new SolidColorBrush(Color.Parse("#06B48A"));
    private static readonly IBrush ColorRed = new SolidColorBrush(Color.Parse("#FF2020"));
    private static readonly IBrush ColorGray = new SolidColorBrush(Color.Parse("#666666"));
    private static readonly IBrush ColorWhite = new SolidColorBrush(Color.Parse("#F0F0F0"));
    private static readonly IBrush ColorDim = new SolidColorBrush(Color.Parse("#999999"));
    private static readonly IBrush RowBg1 = new SolidColorBrush(Color.Parse("#2A2A2A"));
    private static readonly IBrush RowBg2 = new SolidColorBrush(Color.Parse("#232323"));

    private static readonly List<string> SkipList = new()
    {
        "Armoury Crate & Aura Creator Installer",
        "Armoury Crate Control Interface",
        "MyASUS",
        "ASUS Smart Display Control",
        "Aura Wallpaper",
        "Virtual Pet",
        "Virtual Pet- Ultimate Edition",
        "Virtual Assistant",
        "ROG Font V1.5",
    };

    private string? _model;
    private string? _biosVersion;
    private int _updatesCount;
    private bool _fetchFailed;

    public UpdatesWindow()
    {
        InitializeComponent();

        Labels.LanguageChanged += ApplyLabels;
        ApplyLabels();

        Loaded += (_, _) => LoadUpdates();
    }

    private void ApplyLabels()
    {
        Title = Labels.Get("updates_title");
    }

    private void ButtonRefresh_Click(object? sender, RoutedEventArgs e)
    {
        LoadUpdates();
    }

    private void LoadUpdates()
    {
        bool isLenovo = Helpers.AppConfig.IsLenovoDevice();

        // Get model and BIOS from DMI sysfs
        var biosRaw = App.System?.GetBiosVersion() ?? "";
        if (isLenovo)
        {
            // Lenovo: the support catalog is keyed by machine type (DMI
            // product_name, e.g. "83DX"); BIOS version is the whole DMI
            // string (e.g. "NZCN26WW"), not a dot-separated pair.
            _model = Helpers.AppConfig.GetModel();
            _biosVersion = string.IsNullOrWhiteSpace(biosRaw) ? null : biosRaw.Trim();
        }
        else
        {
            var parts = biosRaw.Split('.');
            if (parts.Length >= 2)
            {
                _model = parts[0];
                _biosVersion = parts[1];
            }
            else
            {
                _model = biosRaw;
                _biosVersion = null;
            }

            // ROG NUC: BIOS prefix (e.g. JNARLR79) is not a support catalog
            // model, the DMI product name is. Upstream seerge/g-helper#6073.
            if (Helpers.AppConfig.ContainsModel("NUC"))
                _model = Helpers.AppConfig.GetModelShort();
        }

        var modelName = App.System?.GetModelName() ?? Labels.Get("unknown");
        Title = Labels.Format("updates_title_format", modelName, _model ?? "", _biosVersion ?? "?");

        _updatesCount = 0;
        _fetchFailed = false;
        labelUpdates.Text = Labels.Get("checking");
        labelUpdates.Foreground = ColorGreen;

        // Clear tables
        panelBios.Children.Clear();
        labelBiosLoading.Text = Labels.Get("loading_bios");
        panelBios.Children.Add(labelBiosLoading);
        panelDrivers.Children.Clear();
        labelDriversLoading.Text = Labels.Get("loading_drivers");
        panelDrivers.Children.Add(labelDriversLoading);

        if (isLenovo)
        {
            // One catalog call covers BIOS and drivers.
            Task.Run(async () => await FetchLenovoUpdatesAsync());
            return;
        }

        string rogParam = Helpers.AppConfig.IsROG() ? "&systemCode=rog" : "";

        // Fetch BIOS
        Task.Run(async () =>
        {
            await FetchDriversAsync(
                $"https://rog.asus.com/support/webapi/product/GetPDBIOS?website=global&model={_model}&cpu={_model}{rogParam}",
                isBios: true);
        });

        // Fetch Drivers
        Task.Run(async () =>
        {
            await FetchDriversAsync(
                $"https://rog.asus.com/support/webapi/product/GetPDDrivers?website=global&model={_model}&cpu={_model}&osid=52{rogParam}",
                isBios: false);
        });
    }

    private struct DriverInfo
    {
        public string Category;
        public string Title;
        public string Version;
        public string DownloadUrl;
        public string Date;
    }

    private async Task FetchDriversAsync(string url, bool isBios)
    {
        var panel = isBios ? panelBios : panelDrivers;

        try
        {
            Helpers.Logger.WriteLine($"Updates: fetching {url}");

            using var httpClient = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All
            });
            httpClient.DefaultRequestHeaders.Add("User-Agent", "G-Helper-Linux/1.0");
            httpClient.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate, br");
            httpClient.Timeout = TimeSpan.FromSeconds(15);

            var json = await httpClient.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement;
            var result = data.GetProperty("Result");

            // Fallback for bugged API (empty result)
            JsonDocument? doc2 = null;
            if (result.ToString() == "" || !result.TryGetProperty("Obj", out var objProp)
                || objProp.ValueKind != System.Text.Json.JsonValueKind.Array || objProp.GetArrayLength() == 0)
            {
                var urlFallback = url + "&tag=" + new Random().Next(10, 99);
                Helpers.Logger.WriteLine($"Updates: retrying with fallback {urlFallback}");
                json = await httpClient.GetStringAsync(urlFallback);
                doc2 = JsonDocument.Parse(json);
                data = doc2.RootElement;
            }

            var resultObj = data.GetProperty("Result");
            var drivers = new List<DriverInfo>();

            if (!resultObj.TryGetProperty("Obj", out var groups)
                || groups.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                // API returned no data for this model (non-ASUS hardware, unknown model)
                groups = default;
            }

            for (int i = 0; i < (groups.ValueKind == System.Text.Json.JsonValueKind.Array ? groups.GetArrayLength() : 0); i++)
            {
                var categoryName = groups[i].GetProperty("Name").GetString() ?? "";
                var files = groups[i].GetProperty("Files");
                string? oldTitle = null;

                for (int j = 0; j < files.GetArrayLength(); j++)
                {
                    var file = files[j];
                    var title = file.GetProperty("Title").GetString() ?? "";

                    if (title != oldTitle && !SkipList.Contains(title))
                    {
                        var version = (file.GetProperty("Version").GetString() ?? "").Replace("V", "");
                        var downloadUrl = "";
                        if (file.TryGetProperty("DownloadUrl", out var dlProp) &&
                            dlProp.TryGetProperty("Global", out var globalProp))
                        {
                            downloadUrl = globalProp.GetString() ?? "";
                        }
                        var date = file.GetProperty("ReleaseDate").GetString() ?? "";

                        drivers.Add(new DriverInfo
                        {
                            Category = categoryName,
                            Title = title,
                            Version = version,
                            DownloadUrl = downloadUrl,
                            Date = date,
                        });
                    }
                    oldTitle = title;
                }
            }

            // Compare versions for BIOS entries
            int localUpdates = 0;
            foreach (var driver in drivers)
            {
                int status = 0; // 0 = can't check, 1 = newer available, -1 = up to date
                string tooltip = driver.Version;

                if (isBios && !driver.Title.Contains("Firmware") && _biosVersion != null)
                {
                    try
                    {
                        int remote = int.Parse(driver.Version);
                        int local = int.Parse(_biosVersion);
                        status = remote > local ? 1 : -1;
                        tooltip = Labels.Format("download_tooltip", driver.Version, _biosVersion);
                    }
                    catch
                    {
                        status = 0;
                    }
                }
                else if (!isBios)
                {
                    // On Linux we can't easily check installed driver versions via WMI,
                    // so we show them all as "can't check" (gray) - user can click to download
                    status = 0;
                }

                if (status == 1)
                    localUpdates++;

                // Must capture for closure
                var d = driver;
                int s = status;
                string t = tooltip;

                Dispatcher.UIThread.Post(() => AddDriverRow(panel, d, s, t));
            }

            if (localUpdates > 0)
            {
                _updatesCount += localUpdates;
                Dispatcher.UIThread.Post(() =>
                {
                    labelUpdates.Text = Labels.Format("updates_available_format", _updatesCount);
                    labelUpdates.Foreground = ColorRed;
                    labelUpdates.FontWeight = FontWeight.Bold;
                });
            }

            // Clear loading label
            Dispatcher.UIThread.Post(() =>
            {
                // Remove the "Loading..." text if it's still there
                var loading = isBios ? labelBiosLoading : labelDriversLoading;
                if (panel.Children.Contains(loading))
                    panel.Children.Remove(loading);

                if (drivers.Count == 0)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = Labels.Get("no_entries"),
                        Foreground = ColorDim,
                        FontSize = 12
                    });
                }

                // Update header if no updates found
                if (_updatesCount == 0 && !_fetchFailed)
                {
                    labelUpdates.Text = Labels.Get("no_new_updates");
                    labelUpdates.Foreground = ColorGreen;
                }
            });

            doc2?.Dispose();

            Helpers.Logger.WriteLine($"Updates: fetched {drivers.Count} entries from {(isBios ? "BIOS" : "Drivers")} API");
        }
        catch (Exception ex)
        {
            Helpers.Logger.WriteLine($"Updates fetch error: {FetchErrorText(ex)}");
            Dispatcher.UIThread.Post(() =>
            {
                SetFetchFailed();
                panel.Children.Clear();
                panel.Children.Add(new TextBlock
                {
                    Text = Labels.Format("fetch_failed", FetchErrorText(ex)),
                    Foreground = ColorRed,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                });
            });
        }
    }

    private const string LenovoCatalogBaseUrl = "https://pcsupport.lenovo.com/us/en/api/v4/downloads/drivers?productId=";

    /// <summary>
    /// Lenovo pcsupport catalog. One call returns BIOS and drivers together; entries
    /// with category "BIOS/UEFI" go to the BIOS panel with a version compare
    /// against the DMI BIOS string (NZCN26WW vs NZCN37WW), the rest land in
    /// the drivers panel as download links.
    /// </summary>
    private async Task FetchLenovoUpdatesAsync()
    {
        string url = LenovoCatalogBaseUrl + WebUtility.UrlEncode(_model ?? "");
        try
        {
            Helpers.Logger.WriteLine($"Updates: fetching {url}");

            using var httpClient = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All
            });
            // The catalog endpoint rejects non-browser user agents.
            httpClient.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
            httpClient.DefaultRequestHeaders.Referrer = new Uri("https://pcsupport.lenovo.com/");
            httpClient.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate, br");
            httpClient.Timeout = TimeSpan.FromSeconds(20);

            using var doc = await ReadLenovoSupportAsync(httpClient, url);

            var biosEntries = new List<DriverInfo>();
            var driverEntries = new List<DriverInfo>();
            void AddEntry(DriverInfo d) =>
                (d.Category.Contains("BIOS", StringComparison.OrdinalIgnoreCase) ? biosEntries : driverEntries).Add(d);

            if (doc.RootElement.TryGetProperty("body", out var body)
                && body.TryGetProperty("DownloadItems", out var items))
            {
                for (int i = 0; i < items.GetArrayLength(); i++)
                {
                    var entry = ParseLenovoDownloadItem(items[i]);
                    if (entry != null)
                        AddEntry(entry.Value);
                }
            }

            // The support site refuses some clients; Lenovo System Update's catalog also lists the updates.
            if (biosEntries.Count + driverEntries.Count == 0)
            {
                Helpers.Logger.WriteLine("Updates: reading the Lenovo update catalog");
                using var catalogClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                foreach (var e in await Helpers.LenovoCatalog.FetchAsync(catalogClient.GetStringAsync, _model ?? ""))
                    AddEntry(new DriverInfo { Category = e.Category, Title = e.Title, Version = e.Version, DownloadUrl = e.DownloadUrl, Date = e.Date });
            }

            int localUpdates = 0;
            foreach (var entry in biosEntries)
            {
                int status = CompareLenovoBiosVersions(entry.Version, _biosVersion);
                string tooltip = status == 0
                    ? entry.Version
                    : Labels.Format("download_tooltip", entry.Version, _biosVersion ?? "");
                if (status == 1)
                    localUpdates++;
                var d = entry;
                int s = status;
                string t = tooltip;
                Dispatcher.UIThread.Post(() => AddDriverRow(panelBios, d, s, t));
            }
            foreach (var entry in driverEntries)
            {
                var d = entry;
                Dispatcher.UIThread.Post(() => AddDriverRow(panelDrivers, d, 0, d.Version));
            }

            if (localUpdates > 0)
            {
                _updatesCount += localUpdates;
                Dispatcher.UIThread.Post(() =>
                {
                    labelUpdates.Text = Labels.Format("updates_available_format", _updatesCount);
                    labelUpdates.Foreground = ColorRed;
                    labelUpdates.FontWeight = FontWeight.Bold;
                });
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (panelBios.Children.Contains(labelBiosLoading))
                    panelBios.Children.Remove(labelBiosLoading);
                if (panelDrivers.Children.Contains(labelDriversLoading))
                    panelDrivers.Children.Remove(labelDriversLoading);

                if (biosEntries.Count == 0)
                    panelBios.Children.Add(new TextBlock { Text = Labels.Get("no_entries"), Foreground = ColorDim, FontSize = 12 });
                if (driverEntries.Count == 0)
                    panelDrivers.Children.Add(new TextBlock { Text = Labels.Get("no_entries"), Foreground = ColorDim, FontSize = 12 });

                if (_updatesCount == 0)
                {
                    labelUpdates.Text = Labels.Get("no_new_updates");
                    labelUpdates.Foreground = ColorGreen;
                }
            });

            Helpers.Logger.WriteLine($"Updates: fetched {biosEntries.Count} BIOS + {driverEntries.Count} driver entries from Lenovo catalog");
        }
        catch (Exception ex)
        {
            Helpers.Logger.WriteLine($"Updates fetch error (Lenovo): {FetchErrorText(ex)}");
            Dispatcher.UIThread.Post(() =>
            {
                SetFetchFailed();
                foreach (var panel in new[] { panelBios, panelDrivers })
                {
                    panel.Children.Clear();
                    panel.Children.Add(new TextBlock
                    {
                        Text = Labels.Format("fetch_failed", FetchErrorText(ex)),
                        Foreground = ColorRed,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
            });
        }
    }

    /// The support site's catalog, or an empty object when the request fails.
    private static async Task<JsonDocument> ReadLenovoSupportAsync(HttpClient httpClient, string url)
    {
        try
        {
            return JsonDocument.Parse(await httpClient.GetStringAsync(url));
        }
        catch (Exception ex)
        {
            Helpers.Logger.WriteLine($"Updates fetch error (Lenovo support site): {FetchErrorText(ex)}");
            return JsonDocument.Parse("{}");
        }
    }

    /// Release builds have no .NET error texts (UseSystemResourceKeys): show the HTTP status.
    private static string FetchErrorText(Exception ex) =>
        ex is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" : ex.Message;

    /// UI thread. A failed fetch shows "Can't check" instead of "No new updates".
    private void SetFetchFailed()
    {
        _fetchFailed = true;
        if (_updatesCount > 0)
            return;
        labelUpdates.Text = Labels.Get("cant_check");
        labelUpdates.Foreground = ColorDim;
    }

    /// One catalog DownloadItem -> DriverInfo. Prefers the EXE file, then ZIP,
    /// then the first file for the download link. Null when no file exists.
    private static DriverInfo? ParseLenovoDownloadItem(JsonElement item)
    {
        try
        {
            string category = item.TryGetProperty("Category", out var cat)
                && cat.TryGetProperty("Name", out var catName)
                ? catName.GetString() ?? "" : "";
            string title = item.TryGetProperty("Title", out var t) ? t.GetString() ?? "" : "";
            string version = item.TryGetProperty("SummaryInfo", out var si)
                && si.TryGetProperty("Version", out var v)
                ? v.GetString() ?? "" : "";

            if (!item.TryGetProperty("Files", out var files) || files.GetArrayLength() == 0)
                return null;

            JsonElement? mainFile = null;
            foreach (var preferred in new[] { "exe", "zip" })
            {
                for (int i = 0; i < files.GetArrayLength() && mainFile == null; i++)
                {
                    if (files[i].TryGetProperty("TypeString", out var ts)
                        && string.Equals(ts.GetString(), preferred, StringComparison.OrdinalIgnoreCase))
                        mainFile = files[i];
                }
                if (mainFile != null)
                    break;
            }
            mainFile ??= files[0];

            string downloadUrl = mainFile.Value.TryGetProperty("URL", out var u) ? u.GetString() ?? "" : "";
            string date = "";
            if (mainFile.Value.TryGetProperty("Date", out var dateNode)
                && dateNode.TryGetProperty("Unix", out var unix)
                && long.TryParse(unix.ToString(), out long unixMs))
            {
                date = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToString("yyyy/MM/dd");
            }

            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(downloadUrl))
                return null;

            return new DriverInfo
            {
                Category = category,
                Title = title,
                Version = version,
                DownloadUrl = downloadUrl,
                Date = date,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Compare Lenovo BIOS version strings like "NZCN37WW" vs "NZCN26WW":
    /// same alpha prefix, numeric build in the middle. Returns 1 when the
    /// remote is newer, -1 when up to date, 0 when not comparable.
    /// </summary>
    private static int CompareLenovoBiosVersions(string? remote, string? local)
    {
        var (remotePrefix, remoteNum) = SplitLenovoBiosVersion(remote);
        var (localPrefix, localNum) = SplitLenovoBiosVersion(local);
        if (remoteNum < 0 || localNum < 0)
            return 0;
        if (!string.Equals(remotePrefix, localPrefix, StringComparison.OrdinalIgnoreCase))
            return 0;
        return remoteNum > localNum ? 1 : -1;
    }

    private static (string prefix, int number) SplitLenovoBiosVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return ("", -1);
        string s = version.Trim();
        int start = 0;
        while (start < s.Length && !char.IsDigit(s[start]))
            start++;
        int end = start;
        while (end < s.Length && char.IsDigit(s[end]))
            end++;
        if (start == end)
            return ("", -1);
        return (s.Substring(0, start), int.Parse(s.Substring(start, end - start)));
    }

    private int _rowIndex;

    private void AddDriverRow(StackPanel panel, DriverInfo driver, int status, string tooltip)
    {
        // Row: [Category | Title | Date | Version (link)]
        var rowBg = (_rowIndex % 2 == 0) ? RowBg1 : RowBg2;
        _rowIndex++;

        var grid = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("100,*,80,120"),
            Background = rowBg,
            Margin = new Avalonia.Thickness(0, 1),
        };

        // Category
        grid.Children.Add(new TextBlock
        {
            Text = driver.Category,
            Foreground = ColorDim,
            FontSize = 11,
            Padding = new Avalonia.Thickness(6, 4),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            [Grid.ColumnProperty] = 0,
        });

        // Title
        grid.Children.Add(new TextBlock
        {
            Text = driver.Title,
            Foreground = ColorWhite,
            FontSize = 11,
            Padding = new Avalonia.Thickness(6, 4),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            [Grid.ColumnProperty] = 1,
        });

        // Date
        grid.Children.Add(new TextBlock
        {
            Text = driver.Date,
            Foreground = ColorDim,
            FontSize = 11,
            Padding = new Avalonia.Thickness(6, 4),
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 2,
        });

        // Version (clickable link)
        var versionColor = status switch
        {
            1 => ColorRed,     // newer available
            -1 => ColorGreen,  // up to date
            _ => ColorGray     // can't check
        };

        var versionText = driver.Version.Replace("latest version at the ", "");
        var versionBtn = new Button
        {
            Name = "buttonDriverVersion",
            Content = versionText,
            Foreground = versionColor,
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            Padding = new Avalonia.Thickness(6, 4),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            FontSize = 11,
            FontWeight = status == 1 ? FontWeight.Bold : FontWeight.Normal,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 3,
        };

        if (!string.IsNullOrEmpty(driver.DownloadUrl))
        {
            string url = driver.DownloadUrl;
            versionBtn.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Helpers.Logger.WriteLine($"Failed to open URL: {ex.Message}");
                }
            };
            ToolTip.SetTip(versionBtn, tooltip + "\n" + Labels.Get("click_to_download"));
        }
        else
        {
            ToolTip.SetTip(versionBtn, tooltip);
        }

        grid.Children.Add(versionBtn);
        panel.Children.Add(grid);
    }
}
