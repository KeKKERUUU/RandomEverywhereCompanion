using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    public ICommand LoadVariantsCommand { get; private set; } = null!;
    public ICommand SaveVariantsCommand { get; private set; } = null!;
    public ObservableCollection<CompanionChoice> VariantMessages { get; } = [];
    private string _variantPack = string.Empty;
    private string _variantText = string.Empty;
    private bool _refreshingVariants;
    public string VariantText { get => _variantText; set => SetProperty(ref _variantText, value); }
    private CompanionChoice? _variantMessage;
    public CompanionChoice? VariantMessage
    {
        get => _variantMessage;
        set
        {
            if (ReferenceEquals(value, _variantMessage)) return;
            if (!_refreshingVariants && !TryDiscardVariantEdits()) { OnPropertyChanged(); return; }
            if (SetProperty(ref _variantMessage, value)) { VariantText = value?.Detail ?? string.Empty; RefreshCommands(); }
        }
    }
    private bool TryDiscardVariantEdits()
    {
        if (VariantMessage is null || VariantText == VariantMessage.Detail) return true;
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Variants.Discard"))) return false;
        VariantText = VariantMessage.Detail;
        return true;
    }
    private async Task LoadVariantsAsync()
    {
        if (!TryDiscardVariantEdits()) return;
        await ExecuteAsync(async () =>
    {
        await EnsureRuntimeAsync();
        var pack = TextPack?.Id ?? string.Empty;
        var result = await _runtime!.RequestAsync("variant-list", new { Pack = pack });
        _variantPack = pack;
        ApplyVariants(result);
        });
    }
    private async Task SaveVariantsAsync()
    {
        if (VariantMessage is null || !_dialogs.Confirm(AppEdition.ProductName, T("C.Variants.Confirm"))) return;
        await ExecuteAsync(async () => ApplyVariants(await _runtime!.RequestAsync("variant-save", new
        {
            Pack = _variantPack, Key = VariantMessage.Id, Options = VariantText
        })));
    }
    private void ApplyVariants(JsonElement result)
    {
        _refreshingVariants = true;
        try
        {
        string? selected = VariantMessage?.Id;
        VariantMessages.Clear();
        foreach (var message in result.EnumerateArray())
        {
            string key = message.GetProperty("Key").GetString()!;
            VariantMessages.Add(new CompanionChoice(key, key, message.GetProperty("Options").GetString()!));
        }
        VariantMessage = VariantMessages.FirstOrDefault(message => message.Id == selected) ?? VariantMessages.FirstOrDefault();
        }
        finally { _refreshingVariants = false; }
    }
}
