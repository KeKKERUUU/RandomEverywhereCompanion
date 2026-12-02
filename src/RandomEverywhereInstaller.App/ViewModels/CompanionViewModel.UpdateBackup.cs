using System.IO;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>Optional folder with a backup copy of the next program build, looked at by the program update check (silently ignored when empty, missing or without a newer build).</summary>
public sealed partial class CompanionViewModel
{
    private ICommand? _browseUpdateBackupCommand;
    private ICommand? _clearUpdateBackupCommand;

    public string UpdateBackupPath
    {
        get => _settings.UpdateBackupFolder;
        private set
        {
            if (value == _settings.UpdateBackupFolder) return;
            _settings.UpdateBackupFolder = value; _store.Save(_settings);
            UpdateBackupFolder.Current = value;
            OnPropertiesChanged(nameof(UpdateBackupPath), nameof(HasUpdateBackupPath));
        }
    }

    public bool HasUpdateBackupPath => UpdateBackupPath.Length > 0;

    public ICommand BrowseUpdateBackupCommand => _browseUpdateBackupCommand ??= new RelayCommand(() =>
    {
        var selected = _folders.PickFolder(Directory.Exists(UpdateBackupPath) ? UpdateBackupPath : string.Empty, T("C.Upd.BackupFolder"));
        if (!string.IsNullOrWhiteSpace(selected)) UpdateBackupPath = selected;
    }, () => !IsBusy);

    public ICommand ClearUpdateBackupCommand => _clearUpdateBackupCommand ??= new RelayCommand(() => UpdateBackupPath = string.Empty, () => !IsBusy && HasUpdateBackupPath);
}
