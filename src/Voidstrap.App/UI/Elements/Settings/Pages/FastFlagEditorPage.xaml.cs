using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Voidstrap.Models;
using Voidstrap.Resources;
using Voidstrap.UI.Elements.Dialogs;
using Wpf.Ui.Controls;
using Wpf.Ui.Mvvm.Contracts;

namespace Voidstrap.UI.Elements.Settings.Pages;

public partial class FastFlagEditorPage : UiPage
{
    public static class FastFlagTagHelper
    {
        private static readonly string[] Prefixes = { "DFFlag", "DFInt", "DFString", "DFLog", "FFlag", "FInt", "FString", "FLog", "SFFlag", "SFInt", "SFString" };

        private static readonly (string Tag, string[] Words)[] Rules =
        {
            ("Performance", new[] { "perf", "performance", "fps", "frame", "frames", "framerate", "frm", "thread", "threads", "scheduler", "budget", "throttle", "throttling", "cpu", "memory", "cache", "latency", "optimize", "optimization" }),
            ("Fix", new[] { "fix", "fixes", "crash", "crashes", "stability", "workaround", "bug" }),
            ("Experimental", new[] { "experimental", "experiment", "beta", "preview", "prototype" }),
            ("Graphics", new[] { "graphics", "render", "rendering", "renderer", "quality", "gpu", "shader", "shaders", "postfx", "texture", "textures", "blur", "voxel", "detail", "lighting", "shadow", "shadows", "msaa", "antialiasing", "fx", "d3", "d11", "d3d11", "vulkan", "opengl", "metal", "grass", "terrain", "particles", "sky" }),
            ("LOD", new[] { "lod", "distance", "detail", "cull", "culling" }),
            ("UI", new[] { "ui", "ux", "gui", "menu", "title", "interface", "topbar", "chat", "hud", "font", "dpi", "fullscreen", "window" }),
        };

        private static readonly ConcurrentDictionary<string, List<string>> Cache = new(StringComparer.Ordinal);

        private static HashSet<string> Words(string name)
        {
            foreach (string prefix in Prefixes)
            {
                if (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal) && char.IsUpper(name[prefix.Length]))
                {
                    name = name.Substring(prefix.Length);
                    break;
                }
            }
            HashSet<string> words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            StringBuilder current = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool boundary =
                    !char.IsLetterOrDigit(c)
                    || (current.Length > 0 && char.IsUpper(c) && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                    || (current.Length > 0 && char.IsDigit(c) != char.IsDigit(name[i - 1]) && !(char.IsDigit(c) && char.IsUpper(name[i - 1])));
                if (boundary && current.Length > 0)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
                if (char.IsLetterOrDigit(c))
                    current.Append(c);
            }
            if (current.Length > 0)
                words.Add(current.ToString());
            return words;
        }

        public static List<string> GetTags(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return new List<string> { "Unknown" };
            return Cache.GetOrAdd(name, static key =>
            {
                HashSet<string> words = Words(key);
                List<string> tags = new List<string>();
                foreach ((string tag, string[] tokens) in Rules)
                {
                    foreach (string token in tokens)
                    {
                        if (words.Contains(token))
                        {
                            tags.Add(tag);
                            break;
                        }
                    }
                }
                if (tags.Count == 0)
                    tags.Add("Unknown");
                return tags;
            });
        }
    }

    public enum FlagHistoryAction
    {
        Added,
        Edited,
        Renamed,
        Deleted,
        Imported,
        Cleared,
        Restored,
    }

    public class FlagHistoryEntry
    {
        public FlagHistoryAction Action { get; set; }

        public string FlagName { get; set; } = string.Empty;

        public string? OldValue { get; set; }

        public string? NewValue { get; set; }

        public DateTime Timestamp { get; set; }

        public Dictionary<string, string>? Snapshot { get; set; }

        public override string ToString()
        {
            string time = Timestamp.ToString("HH:mm:ss");
            return Action switch
            {
                FlagHistoryAction.Added => $"{time}  Added '{FlagName}' with value '{NewValue}'",
                FlagHistoryAction.Edited => $"{time}  Changed '{FlagName}' from '{OldValue}' to '{NewValue}'",
                FlagHistoryAction.Renamed => $"{time}  Renamed '{FlagName}' to '{NewValue}'",
                FlagHistoryAction.Deleted => $"{time}  Deleted '{FlagName}', was '{OldValue}'",
                FlagHistoryAction.Imported => $"{time}  Imported {FlagName}",
                FlagHistoryAction.Cleared => $"{time}  Deleted all flags ({FlagName})",
                FlagHistoryAction.Restored => $"{time}  Reverted '{FlagName}'",
                _ => $"{time}  '{FlagName}'",
            };
        }
    }

    private const int MaxHistoryEntries = 100;

    private const int MaxSnapshotHistoryEntries = 2;

    private const int SearchDebounceMs = 180;

    private readonly ObservableCollection<FlagHistoryEntry> _flagHistory = new ObservableCollection<FlagHistoryEntry>();
    private CancellationTokenSource? _dropImport;

    private static readonly HashSet<string> _presetFlagValues = new HashSet<string>(
        FastFlagManager.PresetFlags.Values,
        StringComparer.Ordinal
    );

    private static readonly JsonSerializerOptions _indentedJson = new JsonSerializerOptions { WriteIndented = true };

    private static readonly JsonSerializerOptions _lenientJson = new JsonSerializerOptions
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly ImageSource _presetCheck = LoadIcon("pack://application:,,,/Resources/Checkmark.ico");

    private static readonly ImageSource _presetCross = LoadIcon("pack://application:,,,/Resources/CrossMark.ico");

    private static readonly string[] _flagSourceUrls = new string[]
    {
        "https://raw.githubusercontent.com/MaximumADHD/Roblox-FFlag-Tracker/refs/heads/main/PCClientBootstrapper.json",
        "https://raw.githubusercontent.com/MaximumADHD/Roblox-FFlag-Tracker/refs/heads/main/PCStudioApp.json",
        "https://raw.githubusercontent.com/MaximumADHD/Roblox-FFlag-Tracker/refs/heads/main/PCDesktopClient.json",
        "https://raw.githubusercontent.com/MaximumADHD/Roblox-Client-Tracker/refs/heads/roblox/FVariables.txt",
        "https://clientsettings.roblox.com/v2/settings/application/PCDesktopClient",
    };

    private static readonly string[] _flagPrefixes = new string[]
    {
        "FFlag",
        "DFFlag",
        "SFFlag",
        "FInt",
        "DFInt",
        "FString",
        "DFString",
        "FLog",
        "DFLog",
        "FDouble",
    };

    private static volatile HashSet<string>? _knownFlags;

    private static Task? _knownFlagsTask;

    private readonly ObservableCollection<FastFlag> _allFlags = new ObservableCollection<FastFlag>();

    private readonly DispatcherTimer _searchDebounce;

    private ListCollectionView? _view;

    private bool _showPresets = true;

    private string _searchFilter = string.Empty;

    private bool _suppressSearchChanged;

    private bool _suggestionVisible;

    private bool _searchTimerAttached;

    private static ImageSource LoadIcon(string uri)
    {
        if (Voidstrap.Utility.Platform.UsesPortableUi)
        {
            ImageSource? portable = Voidstrap.Utility.SafeImaging.FromUri(new Uri(uri, UriKind.Absolute));
            if (portable != null)
                return portable;
        }
        BitmapImage image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(uri, UriKind.Absolute);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    public FastFlagEditorPage()
    {
        InitializeComponent();
        Voidstrap.UI.Elements.Editor.VisualStudioTheme.Apply(this);
        TogglePresetsButton.IsChecked = true;
        _searchDebounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(SearchDebounceMs) };
        HistoryListBox.ItemsSource = _flagHistory;
        UpdateHistoryCount();
    }

    private void EditorSettings_Click(object sender, RoutedEventArgs e) =>
        new Voidstrap.UI.Elements.Editor.EditorSettingsWindow(DataGrid, App.Settings.Prop.FastFlagEditorAppearance).ShowOwnedDialog();

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Voidstrap.UI.Elements.Editor.EditorAppearance.Apply(DataGrid, App.Settings.Prop.FastFlagEditorAppearance);
        _lastState ??= SnapshotProp();
        if (!_searchTimerAttached)
        {
            _searchDebounce.Tick += SearchDebounce_Tick;
            _searchTimerAttached = true;
        }
        RegisterMcpEditor();
        ReloadList();
        try
        {
            await EnsureKnownFlagsAsync();
        }
        catch (Exception ex)
        {
            App.Logger.WriteLine("FastFlagEditor::KnownFlags", "Known flag list unavailable: " + ex.Message);
            _knownFlagsTask = null;
            return;
        }
        UpdateExistsColumn();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _dropImport?.Cancel();
        UnregisterMcpEditor();
        _searchDebounce.Stop();
        if (_searchTimerAttached)
        {
            _searchDebounce.Tick -= SearchDebounce_Tick;
            _searchTimerAttached = false;
        }
        CancelPendingEdit();
    }

    private void CancelPendingEdit()
    {
        try
        {
            DataGrid.CommitEdit(DataGridEditingUnit.Cell, exitEditingMode: true);
            DataGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
        }
        catch
        {
            try
            {
                DataGrid.CancelEdit(DataGridEditingUnit.Row);
            }
            catch { }
        }
    }

    private static Task EnsureKnownFlagsAsync()
    {
        if (_knownFlags != null)
        {
            return Task.CompletedTask;
        }
        return _knownFlagsTask ??= LoadKnownFlagsCoreAsync();
    }

    private static async Task LoadKnownFlagsCoreAsync()
    {
        List<string>[] results = await Task.WhenAll(_flagSourceUrls.Select(FetchFlagNamesAsync))
            .ConfigureAwait(continueOnCapturedContext: false);
        HashSet<string> set = new HashSet<string>(StringComparer.Ordinal);
        foreach (List<string> names in results)
        {
            set.UnionWith(names);
        }
        if (set.Count > 0)
        {
            _knownFlags = set;
        }
        else
        {
            _knownFlagsTask = null;
        }
    }

    private static async Task<List<string>> FetchFlagNamesAsync(string url)
    {
        List<string> names = new List<string>();
        try
        {
            string content = await Voidstrap.Utility.Http.GetString(url).ConfigureAwait(continueOnCapturedContext: false);
            if (url.EndsWith(".json", StringComparison.Ordinal) || url.Contains("clientsettings.roblox.com"))
            {
                using JsonDocument doc = JsonDocument.Parse(content);
                JsonElement root = doc.RootElement;
                if (
                    root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("applicationSettings", out JsonElement nested)
                    && nested.ValueKind == JsonValueKind.Object
                )
                {
                    root = nested;
                }
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in root.EnumerateObject())
                    {
                        names.Add(prop.Name);
                    }
                }
            }
            else
            {
                using StringReader reader = new StringReader(content);
                string? line;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(continueOnCapturedContext: false)) != null)
                {
                    string name = ParseFlagLine(line);
                    if (name.Length != 0)
                    {
                        names.Add(name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            App.Logger.WriteLine("FastFlagEditor::KnownFlags", "Failed to fetch " + url + ": " + ex.Message);
        }
        return names;
    }

    private static string ParseFlagLine(string line)
    {
        line = line.Trim();
        if (line.Length == 0)
        {
            return string.Empty;
        }
        string tag = string.Empty;
        while (line.StartsWith('['))
        {
            int close = line.IndexOf(']');
            if (close < 0)
            {
                return string.Empty;
            }
            tag = line.Substring(1, close - 1).Trim();
            line = line.Substring(close + 1).Trim();
        }
        int eq = line.IndexOf('=');
        if (eq >= 0)
        {
            line = line.Substring(0, eq).Trim();
        }
        int space = line.IndexOf(' ');
        if (space >= 0)
        {
            line = line.Substring(0, space);
        }
        if (line.Length == 0)
        {
            return string.Empty;
        }
        if (HasFlagPrefix(line))
        {
            return line;
        }
        if (tag.Length != 0 && HasFlagPrefix(tag + line))
        {
            return tag + line;
        }
        return string.Empty;
    }

    private static bool HasFlagPrefix(string name)
    {
        foreach (string prefix in _flagPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private void UpdateExistsColumn()
    {
        HashSet<string>? known = _knownFlags;
        if (known == null)
        {
            return;
        }
        foreach (FastFlag flag in _allFlags)
        {
            flag.Index = known.Contains(flag.Name);
        }
    }

    private async void KickKnownFlagsRefresh()
    {
        try
        {
            await EnsureKnownFlagsAsync();
        }
        catch (Exception ex)
        {
            App.Logger.WriteLine("FastFlagEditor::KnownFlags", "Known flag list unavailable: " + ex.Message);
            _knownFlagsTask = null;
            return;
        }
        UpdateExistsColumn();
    }

    private static FastFlag CreateFlag(string name, string value)
    {
        bool isPreset = _presetFlagValues.Contains(name);
        return new FastFlag
        {
            Name = name,
            Value = value,
            Preset = isPreset ? _presetCheck : _presetCross,
        };
    }

    private void ReloadList()
    {
        CancelPendingEdit();

        List<FastFlag> rebuilt = new List<FastFlag>(App.FastFlags.Prop.Count);
        foreach (KeyValuePair<string, object> kvp in App.FastFlags.Prop)
        {
            rebuilt.Add(CreateFlag(kvp.Key, kvp.Value?.ToString() ?? string.Empty));
        }
        rebuilt.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        if (_view == null)
        {
            foreach (FastFlag flag in rebuilt)
            {
                _allFlags.Add(flag);
            }
            _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_allFlags);
            _view.Filter = FilterFlag;
            DataGrid.ItemsSource = _view;
        }
        else
        {
            _allFlags.Clear();
            foreach (FastFlag flag in rebuilt)
            {
                _allFlags.Add(flag);
            }
            _view.Refresh();
        }

        UpdateExistsColumn();
        UpdateCounters();
        UpdateEmptyState();
    }

    private bool FilterFlag(object item)
    {
        if (item is not FastFlag flag)
        {
            return false;
        }
        if (!_showPresets && _presetFlagValues.Contains(flag.Name))
        {
            return false;
        }
        if (_searchFilter.Length != 0 && !flag.Name.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private void RefreshView()
    {
        if (_view == null)
        {
            return;
        }
        CancelPendingEdit();
        _view.Refresh();
        UpdateCounters();
        UpdateEmptyState();
    }

    private int VisibleCount => _view?.Count ?? _allFlags.Count;

    private void InsertSorted(FastFlag flag)
    {
        int index = 0;
        while (index < _allFlags.Count && string.Compare(_allFlags[index].Name, flag.Name, StringComparison.OrdinalIgnoreCase) < 0)
        {
            index++;
        }
        _allFlags.Insert(index, flag);
    }

    private void UpdateEmptyState()
    {
        if (VisibleCount > 0)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            return;
        }
        string text;
        Wpf.Ui.Common.SymbolRegular icon;
        if (App.FastFlags.Prop.Count == 0)
        {
            text = "Go to FFlag Settings to add Preset FFlags.";
            icon = Wpf.Ui.Common.SymbolRegular.Flag24;
        }
        else if (_searchFilter.Length != 0)
        {
            text = "No flags match your search.";
            icon = Wpf.Ui.Common.SymbolRegular.Search24;
        }
        else if (!_showPresets)
        {
            text = "All of your flags are presets. Enable Show Preset Flags to view them.";
            icon = Wpf.Ui.Common.SymbolRegular.Flag24;
        }
        else
        {
            text = "Go to FFlag Settings to add Preset FFlags.";
            icon = Wpf.Ui.Common.SymbolRegular.Flag24;
        }
        EmptyStateIcon.Symbol = icon;
        EmptyStateTextBlock.Text = text;
        EmptyStatePanel.Visibility = Visibility.Visible;
    }

    private void UpdateCounters()
    {
        int total = App.FastFlags.Prop.Count;
        TotalFlagsTextBlock.Text = string.Format(Strings.Ui_FlagsAdded, total);
    }

    private static Dictionary<string, string> SnapshotProp()
    {
        return App.FastFlags.Prop.ToDictionary(
            (KeyValuePair<string, object> x) => x.Key,
            (KeyValuePair<string, object> x) => x.Value?.ToString() ?? string.Empty,
            StringComparer.Ordinal
        );
    }

    private Dictionary<string, string> CaptureProfileSnapshot()
    {
        DataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        DataGrid.CommitEdit(DataGridEditingUnit.Row, true);
        Dictionary<string, string> snapshot = SnapshotProp();
        foreach (FastFlag flag in _allFlags)
        {
            if (!string.IsNullOrWhiteSpace(flag.Name))
                snapshot[flag.Name] = flag.Value ?? string.Em
