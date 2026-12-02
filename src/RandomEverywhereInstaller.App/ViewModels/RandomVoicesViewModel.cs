using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Localization;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed class PoolVoiceRow(string id, string name, string sex, string quality, string usedBy) : ObservableObject
{
    private bool _checked;
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Sex { get; } = string.IsNullOrEmpty(sex) ? "?" : sex;
    public string Quality { get; } = quality;
    public string UsedBy { get; } = usedBy;
    public bool Checked { get => _checked; set => SetProperty(ref _checked, value); }
    internal int QualityRank => Quality switch { "x_low" => 0, "low" => 1, "medium" => 2, "high" => 3, _ => 2 };
}

/// <summary>An installed voice pack without a mapping, as a ticked row of the picker.</summary>
public sealed class MappingPackRow(string id, string name, string detail) : ObservableObject
{
    private bool _checked = true;
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    public bool Checked { get => _checked; set => SetProperty(ref _checked, value); }
}

/// <summary>
/// The voices a random actor may take: every voice of the language with its sex, quality and where it is already used, sortable on every column,
/// with copy and paste of the choices through the clipboard. Nothing checked, or everything checked, means every voice.
/// </summary>
public sealed class RandomVoicesViewModel : ObservableObject
{
    public const string ClipHeader = "HPGMC-RANDOM-POOL 1";
    private readonly string _language;
    private readonly ILocalizationService _localization;
    private string _message = string.Empty, _sortColumn = "Name";
    private bool _ascending = true;

    public RandomVoicesViewModel(string title, string language, IEnumerable<PoolVoiceRow> voices, IEnumerable<string> pool, ILocalizationService localization, Action<string>? testVoice = null)
    {
        Title = title; _language = language; _localization = localization; _testVoice = testVoice;
        foreach (var voice in voices) Voices.Add(voice);
        var chosen = new HashSet<string>(pool, StringComparer.Ordinal);
        foreach (var voice in Voices) voice.Checked = chosen.Contains(voice.Id);
        View = new ListCollectionView(Voices);
        ApplySort();
        SortCommand = new RelayCommand<string>(Sort);
        TestCommand = new RelayCommand(TestSelected, () => _testVoice is not null);
        CopyCommand = new RelayCommand(Copy);
        PasteCommand = new RelayCommand(Paste);
        AllCommand = new RelayCommand(() => SetAll(true));
        NoneCommand = new RelayCommand(() => SetAll(false));
    }

    public string Title { get; }
    public ObservableCollection<PoolVoiceRow> Voices { get; } = [];
    public ListCollectionView View { get; }
    public ICommand SortCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand TestCommand { get; }
    private readonly Action<string>? _testVoice;

    /// <summary>The voice selected in the list (or the first checked one) says a sample sentence.</summary>
    private void TestSelected()
    {
        var row = View.CurrentItem as PoolVoiceRow ?? Voices.FirstOrDefault(voice => voice.Checked);
        if (row is not null) _testVoice?.Invoke(row.Id);
    }
    public ICommand PasteCommand { get; }
    public ICommand AllCommand { get; }
    public ICommand NoneCommand { get; }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public string Summary => _localization.GetText("C.Pool.Summary", Voices.Count(voice => voice.Checked), Voices.Count);

    /// <summary>The checked voices; nothing or everything checked is an empty pool, which the engine reads as every voice.</summary>
    public string[] SelectedIds()
    {
        var chosen = Voices.Where(voice => voice.Checked).Select(voice => voice.Id).ToArray();
        return chosen.Length == Voices.Count ? [] : chosen;
    }

    private void SetAll(bool value) { foreach (var voice in Voices) voice.Checked = value; OnPropertyChanged(nameof(Summary)); }
    public void RefreshSummary() => OnPropertyChanged(nameof(Summary));

    private void Sort(string? column)
    {
        if (column is null) return;
        _ascending = column != _sortColumn || !_ascending;
        _sortColumn = column;
        ApplySort();
    }

    private void ApplySort()
    {
        View.CustomSort = new RowComparer(_sortColumn, _ascending);
    }

    private sealed class RowComparer(string column, bool ascending) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (PoolVoiceRow)x!; var b = (PoolVoiceRow)y!;
            var result = column switch
            {
                "Sex" => string.Compare(a.Sex, b.Sex, StringComparison.OrdinalIgnoreCase),
                "Quality" => a.QualityRank - b.QualityRank,
                "Used" => (a.UsedBy.Length > 0 ? 0 : 1) - (b.UsedBy.Length > 0 ? 0 : 1),
                _ => 0
            };
            if (result != 0) return ascending ? result : -result;
            result = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            if (result != 0) return column == "Name" && !ascending ? -result : result;
            return string.CompareOrdinal(a.Id, b.Id);
        }
    }

    private void Copy()
    {
        var voices = Voices.Where(voice => voice.Checked).ToArray();
        if (voices.Length == 0) voices = Voices.ToArray();
        var text = new StringBuilder().Append(ClipHeader).Append("\r\n").Append("lang=").Append(_language).Append("\r\n");
        foreach (var voice in voices) text.Append(voice.Id).Append('\t').Append(voice.Name).Append("\r\n");
        try { Clipboard.SetText(text.ToString()); Message = _localization.GetText("C.Pool.Copied", voices.Length); }
        catch (System.Runtime.InteropServices.ExternalException) { Message = _localization.GetText("C.Pool.ClipboardBusy"); }
    }

    private void Paste()
    {
        string? text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (System.Runtime.InteropServices.ExternalException) { Message = _localization.GetText("C.Pool.ClipboardBusy"); return; }
        var ids = ParseClip(text);
        if (ids is null) { Message = _localization.GetText("C.Pool.NotAList"); return; }
        var known = Voices.ToDictionary(voice => voice.Id, StringComparer.Ordinal);
        var matched = ids.Where(known.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        if (matched.Length == 0) { Message = _localization.GetText("C.Pool.NoneAvailable"); return; }
        foreach (var voice in Voices) voice.Checked = false;
        foreach (var id in matched) known[id].Checked = true;
        Message = _localization.GetText("C.Pool.Pasted", matched.Length, ids.Distinct(StringComparer.Ordinal).Count() - matched.Length);
        OnPropertyChanged(nameof(Summary));
    }

    internal static List<string>? ParseClip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != ClipHeader) return null;
        var ids = new List<string>();
        foreach (var raw in lines.Skip(1))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("lang=", StringComparison.Ordinal)) continue;
            var tab = line.IndexOf('\t');
            var id = tab >= 0 ? line[..tab].Trim() : line;
            if (id.Length > 0) ids.Add(id);
        }
        return ids;
    }
}
