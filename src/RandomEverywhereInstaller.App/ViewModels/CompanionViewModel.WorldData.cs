using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.WorldData;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed record WorldKind(string Id, string Name);
public sealed class WorldField(string key, string label, string value = "", bool flag = false, string hint = "") : ObservableObject
{
    private string _value = value;
    private bool _checked;
    private string _label = label;
    public string Key { get; } = key;
    private string _hint = hint;
    /// <summary>One line under the label saying what to put in the field.</summary>
    public string Hint { get => _hint; set => SetProperty(ref _hint, value); }
    public string Label { get => _label; set => SetProperty(ref _label, value); }
    private bool _enabled = true;
    /// <summary>The marshaller position can be typed only while a marshaller is present.</summary>
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }
    public bool IsFlag { get; } = flag;
    public bool IsText => !IsFlag;
    private bool _required;
    private string _tagText = "";
    /// <summary>A required field must be filled before the entry can be saved.</summary>
    public bool Required { get => _required; set { if (SetProperty(ref _required, value)) OnPropertyChanged(nameof(TagBrush)); } }
    /// <summary>"required" or "optional" in the program language, shown beside the label.</summary>
    public string TagText { get => _tagText; set => SetProperty(ref _tagText, value); }
    public string TagBrush => Required ? "#F3BF5B" : "#8A9BA6";
    public string Value { get => _value; set => SetProperty(ref _value, value); }
    public bool Checked { get => _checked; set => SetProperty(ref _checked, value); }
}

public sealed partial class CompanionViewModel
{
    public ObservableCollection<WorldField> WorldFields { get; } = [];
    public ObservableCollection<WorldEntry> WorldEntries { get; } = [];
    private static readonly string[] WorldWaypointKinds = ["hangar_wps", "hospitals_wps"];
    public IReadOnlyList<WorldKind> WorldKinds => WorldWaypointKinds.Concat(WorldDataService.DatabaseTypes)
        .Select(k => new WorldKind(k, T("C.World.Kind." + k))).ToArray();
    /// <summary>The tabs along the top: the two waypoint pages first, then the HPG databases.</summary>
    private static readonly string[] WorldTabOrder = ["hangar_wps", "hospitals_wps", "H_hospital", "airport", "airport-nocode", "airport-mil", "apron", "H_civil", "runway"];
    public IReadOnlyList<WorldKind> WorldTabs => WorldTabOrder.Select(k => new WorldKind(k, T("C.World.Tab." + k))).ToArray();
    private string _worldKind = "hangar_wps";
    private bool _worldRemoval;
    private WorldEntry? _worldSelected, _worldEditing;
    private string _worldReport = "";
    private CancellationTokenSource? _worldCancellation;
    private WorldDataService WorldService => new(Path.Combine(
        RandomEverywhereInstaller.Storage.CompanionStoragePaths.ValidateRoot(StoragePath, CommunityPath), "WorldData"),
        ensureClosed: () => { if (_soundSimulator()) throw new IOException("Close Microsoft Flight Simulator before modifying offline databases."); });
    private int WorldRevisionForSession()
    {
        try { return WorldService.ReadCounter(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            // Optional world-data corruption must not stop either audio pipeline.
            WorldReport = T("C.World.CounterUnavailable");
            System.Diagnostics.Trace.TraceWarning("World-data revision unavailable: {0}", error);
            return 0;
        }
    }
    public string WorldKindId { get => _worldKind; set { if (!string.IsNullOrEmpty(value) && SetProperty(ref _worldKind, value)) { _worldRemoval = false; OnPropertiesChanged(nameof(WorldRemoval), nameof(WorldCanRemove), nameof(WorldIsHangar), nameof(WorldIsHospital), nameof(WorldShowDiagram), nameof(WorldKindName)); NewWorldEntry(); } } }
    public bool WorldIsHangar { get => WorldKindId == "hangar_wps" && !WorldRemoval; set { if (value) WorldKindId = "hangar_wps"; } }
    public bool WorldIsHospital { get => WorldKindId == "hospitals_wps" && !WorldRemoval; set { if (value) WorldKindId = "hospitals_wps"; } }
    public bool WorldShowDiagram => WorldIsHangar || WorldIsHospital;
    public string WorldKindName => WorldKinds.FirstOrDefault(kind => kind.Id == WorldKindId)?.Name ?? string.Empty;
    /// <summary>Writing to the mission needs the work folder; without it the buttons say why instead of staying grey.</summary>
    public bool WorldWorkFolderMissing => !Directory.Exists(WorkPath);
    public bool WorldCanRemove => WorldKindId is not ("hangar_wps" or "hospitals_wps");
    public bool WorldRemoval { get => _worldRemoval; set { if (SetProperty(ref _worldRemoval, value)) { OnPropertiesChanged(nameof(WorldIsHangar), nameof(WorldIsHospital), nameof(WorldShowDiagram)); NewWorldEntry(); } } }
    public WorldEntry? WorldSelected { get => _worldSelected; set { if (SetProperty(ref _worldSelected, value)) RefreshCommands(); } }
    public string WorldReport { get => _worldReport; private set => SetProperty(ref _worldReport, value); }
    public ICommand OpenWorldDataCommand { get; private set; } = null!;
    public ICommand SaveWorldCommand { get; private set; } = null!;
    public ICommand SaveAndUpdateWorldCommand { get; private set; } = null!;
    public ICommand NewWorldCommand { get; private set; } = null!;
    public ICommand EditWorldCommand { get; private set; } = null!;
    public ICommand RemoveWorldCommand { get; private set; } = null!;
    public ICommand SyncWorldCommand { get; private set; } = null!;
    public ICommand WriteWorldCommand { get; private set; } = null!;
    public ICommand ApplyWorldCommand { get; private set; } = null!;
    public ICommand RestoreWorldCommand { get; private set; } = null!;
    public ICommand ShareWorldCommand { get; private set; } = null!;
    public ICommand CancelWorldCommand { get; private set; } = null!;

    private void InitializeWorldData()
    {
        OpenWorldDataCommand = new AsyncRelayCommand(() => ExecuteAsync(() =>
        {
            if (!TryLeaveAudioEdits()) return Task.CompletedTask;
            EnsureWorkFolder(); ReloadWorld(); if (WorldFields.Count == 0) NewWorldEntry();
            OnPropertyChanged(nameof(WorldWorkFolderMissing));
            OpenOptionsPage("WorldData");
            return Task.CompletedTask;
        }), () => !IsBusy);
        SaveWorldCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(SaveWorldAsync), () => !IsBusy && WorldCanSave);
        SaveAndUpdateWorldCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(SaveAndUpdateWorldAsync), () => !IsBusy && WorldCanSave);
        NewWorldCommand = new RelayCommand(NewWorldEntry, () => !IsBusy);
        EditWorldCommand = new RelayCommand(EditWorldEntry, () => !IsBusy && WorldSelected is not null);
        RemoveWorldCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => ExecuteAsync(async () =>
        {
            var entry = WorldSelected!;
            if (!_dialogs.Confirm(AppEdition.ProductName, T("C.World.RemoveConfirm", entry.Label))) return;
            await WorldService.RemoveAsync(entry); ReloadWorld(); NewWorldEntry();
        })), () => !IsBusy && WorldSelected is not null);
        SyncWorldCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => SyncWorldAsync(true)), () => !IsBusy && Directory.Exists(WorkPath));
        WriteWorldCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => SyncWorldAsync(false)), () => !IsBusy && Directory.Exists(WorkPath));
        ApplyWorldCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => ApplyWorldAsync(false)), () => !IsBusy && HasCommunity);
        RestoreWorldCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => ApplyWorldAsync(true)), () => !IsBusy && HasCommunity);
        ShareWorldCommand = new AsyncRelayCommand(() => ExecuteAsync(() =>
        {
            if (!_dialogs.Confirm(AppEdition.ProductName, T("C.World.ShareConfirm"))) return Task.CompletedTask;
            Clipboard.SetText(WorldService.ShareText());
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(WorldDataService.IssueUrl) { UseShellExecute = true });
            WorldReport = T("C.World.Shared"); return Task.CompletedTask;
        }), () => !IsBusy && WorldEntries.Count != 0);
        CancelWorldCommand = new RelayCommand(() => _worldCancellation?.Cancel(), () => _worldCancellation is not null);
        InitializeMissionSettings();
    }

    private void ReloadWorld()
    {
        WorldEntries.Clear(); foreach (var e in WorldService.Entries()) WorldEntries.Add(e);
        WorldSelected = null; RefreshCommands();
    }

    /// <summary>The texts of a field: the one written for the hangar or for the hospital when there is one (the door is not the same point in the two), else the common one.</summary>
    private string WorldText(string prefix, string key)
    {
        var specific = prefix + key + (WorldKindId == "hangar_wps" ? ".hangar" : WorldKindId == "hospitals_wps" ? ".hospital" : WorldKindId == "H_hospital" ? ".hospitaldb" : string.Empty);
        var text = T(specific);
        return text == "[" + specific + "]" ? T(prefix + key) : text;
    }

    public ObservableCollection<WorldField> WorldTextFields { get; } = [];
    public ObservableCollection<WorldField> WorldFlagFields { get; } = [];

    private void RelocalizeWorld()
    {
        OnPropertiesChanged(nameof(WorldKinds), nameof(WorldTabs));
        foreach (var field in WorldFields) { field.Label = WorldText("C.World.Field.", field.Key); field.Hint = WorldText("C.World.Hint.", field.Key); field.TagText = T(field.Required ? "C.World.Required" : "C.World.Optional"); }
        OnPropertyChanged(nameof(WorldKindName));
        UpdateWorldValidity();
    }

    /// <summary>What the entry of this tab cannot be saved without. The marshaller position is required only while a marshaller is present.</summary>
    private bool WorldIsRequired(string key) => key switch
    {
        "position" or "wp1" or "range" => true,
        "name" => !WorldRemoval && (!WorldCanRemove || WorldKindId is "H_hospital" || WorldKindId.StartsWith("airport", StringComparison.Ordinal)),
        _ => false
    };

    private string _worldMissing = "";
    public string WorldMissingText => _worldMissing;
    public bool HasWorldMissing => _worldMissing.Length > 0;
    public bool WorldCanSave => !HasWorldMissing;

    private void UpdateWorldValidity()
    {
        var missing = WorldFields.Where(f => f.Required && f.IsText && f.Value.Trim().Length == 0).Select(f => f.Label.TrimEnd(' ', ':')).ToArray();
        // What is typed must also be what the field asks for: coordinates, or a number of metres.
        var invalid = WorldFields.Where(f => f.IsText && f.Value.Trim().Length > 0 && f.Key switch
        {
            "position" or "wp1" or "wp2" or "wp3" or "marshal" or "ambulance" => !WorldDb.ParseCoordinates(f.Value.Trim(), out _, out _),
            "range" or "radius" => !double.TryParse(f.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var metres) || metres <= 0,
            _ => false
        }).Select(f => f.Label.TrimEnd(' ', ':')).ToArray();
        var text = string.Join("\n", new[] { missing.Length == 0 ? "" : T("C.World.Missing", string.Join("; ", missing)), invalid.Length == 0 ? "" : T("C.World.Invalid", string.Join("; ", invalid)) }.Where(x => x.Length > 0));
        if (text == _worldMissing) return;
        _worldMissing = text;
        OnPropertiesChanged(nameof(WorldMissingText), nameof(HasWorldMissing), nameof(WorldCanSave));
        RefreshCommands();
    }

    private void NewWorldEntry()
    {
        _worldEditing = null; WorldFields.Clear();
        void Add(string key, string value = "", bool flag = false) => WorldFields.Add(new(key, WorldText("C.World.Field.", key), value, flag, WorldText("C.World.Hint.", key)));
        Add("name");
        if (WorldRemoval) { Add("position"); Add("radius", "30"); SplitWorldFields(); return; }
        if (!WorldCanRemove)
        {
            // Name and author first, then the places of the walk in the order a person walks them, then who is present.
            Add("by"); Add("position");
            if (WorldKindId == "hangar_wps") Add("range", "520");
            Add("wp1"); Add("wp2"); Add("wp3");
            if (WorldKindId == "hangar_wps") { Add("boarding", flag: true); Add("deboarding", flag: true); }
            Add("marshal_present", flag: true); Add("marshal");
            LinkPresence("marshal_present", "marshal");
            // Only a hospital can have an ambulance waiting (issue 100); the parking is required while it is present.
            if (WorldKindId == "hospitals_wps") { Add("ambulance_present", flag: true); Add("ambulance"); LinkPresence("ambulance_present", "ambulance"); }
        }
        else
        {
            Add("position");
            if (WorldKindId.StartsWith("airport", StringComparison.Ordinal)) { Add("icao"); Add("iata"); }
            else if (WorldKindId == "H_hospital") Add("pad");
        }
        SplitWorldFields();
    }

    /// <summary>A yes/no choice that enables its position field and makes it required while it is checked.</summary>
    private void LinkPresence(string flagKey, string positionKey)
    {
        var present = WorldFields.First(f => f.Key == flagKey); var position = WorldFields.First(f => f.Key == positionKey);
        position.Enabled = false;
        present.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(WorldField.Checked)) return;
            position.Enabled = present.Checked; position.Required = present.Checked;
            position.TagText = T(position.Required ? "C.World.Required" : "C.World.Optional");
            UpdateWorldValidity();
        };
    }

    /// <summary>The form draws the fields to type and the yes/no choices in two blocks.</summary>
    private void SplitWorldFields()
    {
        foreach (var field in WorldFields)
        {
            field.Required = WorldIsRequired(field.Key);
            field.TagText = field.IsFlag ? "" : T(field.Required ? "C.World.Required" : "C.World.Optional");
            field.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(WorldField.Value)) UpdateWorldValidity(); };
        }
        _worldMissing = "\0"; UpdateWorldValidity();
        WorldTextFields.Clear(); WorldFlagFields.Clear();
        foreach (var field in WorldFields.Where(f => f.Key is not ("marshal_present" or "marshal" or "ambulance_present" or "ambulance"))) (field.IsFlag ? WorldFlagFields : WorldTextFields).Add(field);
        // The marshaller is one choice drawn on one line: present or absent, and where he stands when present.
        WorldMarshalFlag = WorldFields.FirstOrDefault(f => f.Key == "marshal_present");
        WorldMarshalPosition = WorldFields.FirstOrDefault(f => f.Key == "marshal");
        WorldAmbulanceFlag = WorldFields.FirstOrDefault(f => f.Key == "ambulance_present");
        WorldAmbulancePosition = WorldFields.FirstOrDefault(f => f.Key == "ambulance");
    }

    private WorldField? _worldAmbulanceFlag, _worldAmbulancePosition;
    public WorldField? WorldAmbulanceFlag { get => _worldAmbulanceFlag; private set { if (SetProperty(ref _worldAmbulanceFlag, value)) OnPropertyChanged(nameof(HasWorldAmbulance)); } }
    public WorldField? WorldAmbulancePosition { get => _worldAmbulancePosition; private set => SetProperty(ref _worldAmbulancePosition, value); }
    public bool HasWorldAmbulance => _worldAmbulanceFlag is not null;

    private WorldField? _worldMarshalFlag, _worldMarshalPosition;
    public WorldField? WorldMarshalFlag { get => _worldMarshalFlag; private set { if (SetProperty(ref _worldMarshalFlag, value)) OnPropertyChanged(nameof(HasWorldMarshal)); } }
    public WorldField? WorldMarshalPosition { get => _worldMarshalPosition; private set => SetProperty(ref _worldMarshalPosition, value); }
    public bool HasWorldMarshal => _worldMarshalFlag is not null;

    private void EditWorldEntry()
    {
        var entry = WorldSelected!;
        WorldKindId = entry.Kind; WorldRemoval = entry.Removal; NewWorldEntry(); _worldEditing = entry;
        using var doc = JsonDocument.Parse(entry.Json);
        var r = doc.RootElement;
        void Set(string key, string value) { var f = WorldFields.FirstOrDefault(f => f.Key == key); if (f is not null) f.Value = value; }
        string Text(string key) => r.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";
        string Pair(string lat, string lon) => Text(lat).Length == 0 ? "" : Text(lat) + ", " + Text(lon);
        if (r.ValueKind == JsonValueKind.Array)
        {
            Set("position", r[0] + ", " + r[1]); Set("name", r[entry.Kind == "H_hospital" ? 3 : 2].GetString() ?? "");
            if (entry.Kind == "H_hospital") Set("pad", r[2].GetString() ?? "");
            if (entry.Kind.StartsWith("airport", StringComparison.Ordinal)) { Set("icao", r[3].GetString() ?? ""); Set("iata", r[4].GetString() ?? ""); }
        }
        else if (entry.Removal) { Set("name", Text("name")); Set("position", Pair("lat", "lon")); Set("radius", Text("radius_m")); }
        else
        {
            Set("name", Text("id")); Set("by", Text("by")); Set("range", Text("max_rng_m"));
            Set("position", entry.Kind == "hangar_wps" ? Pair("WPspawnlat", "WPspawnlon") : Pair("WPdoorlat", "WPdoorlon"));
            for (var i = 1; i <= 3; i++) Set("wp" + i, Pair("WP" + i + "lat", "WP" + i + "lon"));
            foreach (var f in WorldFields.Where(f => f.IsFlag && f.Key is "boarding" or "deboarding")) f.Checked = Text("technician_" + f.Key) == "yes";
            if (Text("marshal_present") == "yes")
            {
                Set("marshal", Pair("WPMarshalLAT", "WPMarshalLON"));
                var present = WorldFields.FirstOrDefault(f => f.Key == "marshal_present"); if (present is not null) present.Checked = true;
            }
            // An old entry has no ambulance fields: it loads as no.
            if (Text("ambulance_present") == "yes")
            {
                Set("ambulance", Pair("WPAmbLAT", "WPAmbLON"));
                var present = WorldFields.FirstOrDefault(f => f.Key == "ambulance_present"); if (present is not null) present.Checked = true;
            }
        }
    }

    private bool _worldSaved;

    /// <summary>The whole job in one press: the entry goes into the list, then the list into the mission. Each failure is shown where it happens.</summary>
    private async Task SaveAndUpdateWorldAsync()
    {
        _worldSaved = false;
        await SaveWorldAsync().ConfigureAwait(true);
        if (!_worldSaved) return;
        if (WorldWorkFolderMissing) { WorldReport = T("C.World.NoWorkFolder"); Status = WorldReport; StatusColor = "#F01B3B"; return; }
        await SyncWorldAsync(false).ConfigureAwait(true);
    }

    /// <summary>A failed save says so where the buttons are, not only in the status line.</summary>
    private Task SaveWorldAsync() => ExecuteAsync(async () =>
    {
        try { await SaveWorldCoreAsync().ConfigureAwait(true); }
        catch (Exception error) { WorldReport = error.Message; throw; }
    });

    private async Task SaveWorldCoreAsync()
    {
        string Value(string key) => WorldFields.FirstOrDefault(f => f.Key == key)?.Value.Trim() ?? "";
        (string Lat, string Lon) Pair(string key, bool optional = false)
        {
            var value = Value(key);
            if (value.Length == 0 && optional) return ("", "");
            if (!WorldDb.ParseCoordinates(value, out var lat, out var lon)) throw new InvalidDataException(T("C.World.InvalidCoordinates", T("C.World.Field." + key)));
            return (lat.ToString("R", CultureInfo.InvariantCulture), lon.ToString("R", CultureInfo.InvariantCulture));
        }
        var textFields = WorldFields.Where(f => f.Key is "name" or "by" or "icao" or "iata" or "pad").ToArray();
        var bad = textFields.SelectMany(f => WorldDb.Check(f.Label, f.Value)).ToArray();
        if (bad.Length > 0)
        {
            var description = string.Join("\n", bad.Select(b => b.Describe()));
            if (bad.Any(b => b.Suggest.Length == 0)) throw new InvalidDataException(description);
            if (!_dialogs.Confirm(AppEdition.ProductName, T("C.World.AsciiConfirm") + "\n" + description)) return;
            foreach (var f in textFields) f.Value = WorldDb.Replace(f.Value);
        }
        var p = Pair("position"); object? record; string error;
        if (WorldRemoval) record = WorldDb.BuildRemoval(p.Lat, p.Lon, Value("radius"), Value("name"), out error);
        else if (!WorldCanRemove)
        {
            var points = Enumerable.Range(1, 3).Select(i => Pair("wp" + i, true)).ToArray();
            // A marshaller that is present needs its position; one that is absent keeps nothing, whatever is typed.
            (string Lat, string Lon) marshal = WorldFields.FirstOrDefault(f => f.Key == "marshal_present")?.Checked == true ? Pair("marshal") : ("", "");
            (string Lat, string Lon) ambulance = WorldFields.FirstOrDefault(f => f.Key == "ambulance_present")?.Checked == true ? Pair("ambulance") : ("", "");
            record = WorldDb.BuildWaypoint(WorldKindId == "hangar_wps", Value("name"), Value("by"), p.Lat, p.Lon, Value("range"),
                WorldFields.FirstOrDefault(f => f.Key == "boarding")?.Checked == true, WorldFields.FirstOrDefault(f => f.Key == "deboarding")?.Checked == true,
                points.Select(x => x.Lat).ToArray(), points.Select(x => x.Lon).ToArray(), marshal.Lat.Length > 0, marshal.Lat, marshal.Lon, ambulance.Lat.Length > 0, ambulance.Lat, ambulance.Lon, out error);
        }
        else record = WorldDb.BuildDbRecord(WorldKindId, p.Lat, p.Lon, Value("name"), Value("icao"), Value("iata"), Value("pad"), out error);
        if (record is null) throw new InvalidDataException(error);
        var entry = new WorldEntry(WorldKindId, WorldRemoval, JsonSerializer.Serialize(record), Value("name") + " · " + T("C.World.Tab." + WorldKindId).Replace("\n", " ") + " · " + T(WorldRemoval ? "C.World.EntryRemove" : "C.World.EntryAdd"));
        await WorldService.SaveAsync(entry, _worldEditing); ReloadWorld(); NewWorldEntry(); WorldReport = T("C.World.Saved"); _worldSaved = true;
    }

    private async Task SyncWorldAsync(bool download)
    {
        // The places go into the mission: with the simulator running the mission files are in use, so nothing is written and the reason is said (rule of 2026-10-31).
        if (_soundSimulator())
        { WorldReport = T("C.World.SimRunning"); Status = WorldReport; StatusColor = "#F01B3B"; return; }
        if (!_dialogs.Confirm(AppEdition.ProductName, T(download ? "C.World.SyncConfirm" : "C.World.WriteConfirm", WorkPath)))
        { WorldReport = T("C.World.WriteCancelled"); Status = WorldReport; StatusColor = "#E2BD7D"; return; }
        if (IsBusy) { WorldReport = T("C.World.WriteBusy"); Status = WorldReport; StatusColor = "#E2BD7D"; return; }
        using var cancel = new CancellationTokenSource(); _worldCancellation = cancel; RefreshCommands();
        try { await ExecuteAsync(async () =>
        {
            var result = await Task.Run(() => WorldService.SyncAsync(WorkPath, download, cancel.Token));
            WorldReport = T(result.FromCache ? "C.World.Cached" : "C.World.Synced", result.Revision, result.Hangars, result.Hospitals);
            // The copy is read back from the work folder: the person is told whether the file really holds their entries.
            var (verified, detail) = VerifyWorldTable();
            WorldReport = verified ? T("C.World.Verified", WorkPath, detail, result.Hangars, result.Hospitals) : T("C.World.VerifyFailed", WorkPath, detail);
            // A good result is told once, in the form; only a warning or a failure also goes to the status bar.
            if (!verified || result.FromCache) { Status = WorldReport; StatusColor = verified ? "#E2BD7D" : "#F01B3B"; }
            // The mission list of the simulator is rebuilt too, so the next start sees the change.
            var script = MissionScriptPath;
            if (script.Length > 0 && await Task.Run(() => RandomEverywhereInstaller.Infrastructure.Companion.MissionTextService.RefreshMissionIndex(script)).ConfigureAwait(true) is { } indexError)
            { WorldReport += "\n" + T("C.Texts.IndexFailed", indexError); Status = WorldReport; StatusColor = "#F01B3B"; }
        }); }
        finally { _worldCancellation = null; RefreshCommands(); }
    }

    /// <summary>Reads the table back from the work folder and checks that every waypoint of the person's list is in it.</summary>
    private (bool Ok, string Detail) VerifyWorldTable()
    {
        try
        {
            var path = Path.Combine(WorkPath, WorldDataService.TableName);
            if (!File.Exists(path)) return (false, T("C.World.VerifyNoFile"));
            using var table = JsonDocument.Parse(File.ReadAllText(path));
            var missing = new List<string>(); var total = 0;
            foreach (var entry in WorldService.Entries().Where(e => !e.Removal && e.Kind is "hangar_wps" or "hospitals_wps"))
            {
                using var record = JsonDocument.Parse(entry.Json);
                var id = record.RootElement.TryGetProperty("id", out var value) ? value.GetString() : null;
                total++;
                var present = id is not null && table.RootElement.TryGetProperty(entry.Kind, out var rows) && rows.ValueKind == JsonValueKind.Array &&
                    rows.EnumerateArray().Any(row => row.TryGetProperty("id", out var rowId) && string.Equals(rowId.GetString(), id, StringComparison.OrdinalIgnoreCase));
                if (!present) missing.Add(id ?? "?");
            }
            return missing.Count == 0 ? (true, total.ToString(CultureInfo.CurrentCulture)) : (false, T("C.World.VerifyMissing", string.Join("; ", missing)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return (false, error.Message); }
    }

    private async Task ApplyWorldAsync(bool restore)
    {
        using var cancel = new CancellationTokenSource(); _worldCancellation = cancel; RefreshCommands();
        try { await ExecuteAsync(async () =>
        {
            var service = WorldService;
            var plan = await Task.Run(() => service.Plan(CommunityPath, restore), cancel.Token);
            WorldReport = plan.Changes.Count == 0 ? T("C.World.NoChanges") : string.Join("\n", plan.Changes.Select(f =>
            {
                using var before = JsonDocument.Parse(f.Before); using var after = JsonDocument.Parse(f.After);
                return T("C.World.FileChange", Path.GetRelativePath(CommunityPath, f.Path), before.RootElement.GetArrayLength(), after.RootElement.GetArrayLength());
            }));
            if (plan.Changes.Count == 0 || !_dialogs.Confirm(AppEdition.ProductName, T(restore ? "C.World.RestoreConfirm" : "C.World.ApplyConfirm") + "\n\n" + WorldReport)) return;
            try { await Task.Run(() => service.ApplyAsync(plan, cancel.Token)); }
            catch (Exception error) when (Core.Installer.PackagePathException.FindTargetChange(error) is { } changed)
            {
                WorldReport = ErrorTitle(changed);
                throw;
            }
            WorldReport = T("C.World.Applied", plan.Changes.Count);
        }); }
        finally { _worldCancellation = null; RefreshCommands(); }
    }
}
