using System.IO;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using PimpMyWindows.Core.Components;
using PimpMyWindows.Core.Diagnostics;
using PimpMyWindows.Core.Lean;
using PimpMyWindows.Desktop.Services;

namespace PimpMyWindows.Desktop.ViewModels;

public sealed class ThirdPartyItemViewModel : ObservableObject
{
    private readonly Action _changed;
    private bool _isSelected;

    public ThirdPartyItemViewModel(ThirdPartyCandidate candidate, Action changed)
    {
        Candidate = candidate;
        _changed = changed;
        _isSelected = candidate.Advice == ThirdPartyAdvice.Recommended;
    }

    public ThirdPartyCandidate Candidate { get; }

    public string Name => Candidate.Service.DisplayName.Length > 0 ? Candidate.Service.DisplayName : Candidate.Service.Name;

    public string Reason => Candidate.Reason;

    public string MemoryText => LeanPageViewModel.FormatMemory(Candidate.Service.MemoryBytes);

    public bool IsRecommended => Candidate.Advice == ThirdPartyAdvice.Recommended;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _changed();
            }
        }
    }
}

public sealed record LeanPlanRowViewModel(string Name, string Verdict, string Reason, string MemoryText, bool WillChange);

/// <summary>Modo Extremo: reduz serviços inúteis em segundo plano, sempre conferindo dependências e com restauração garantida.</summary>
public sealed class LeanPageViewModel : PageViewModel
{
    private readonly ISystemQuery _query;
    private readonly ComponentService _service;
    private readonly RestorePointCoordinator _restore;
    private readonly IUserPrompt _prompt;
    private readonly AppState _state;
    private readonly string _machineDirectory;
    private readonly string _userDirectory;
    private readonly string _windowsDirectory;
    private IReadOnlyList<ServiceEntry> _inventory = [];
    private bool _hasRealPrinter = true;
    private LeanLevel _level = LeanLevel.Balanced;
    private LeanPlan _plan = new([]);
    private bool _isBusy;
    private bool _loaded;
    private string _diagnosticText = "Lendo os serviços do Windows…";
    private string _planSummary = string.Empty;
    private string _resultText = string.Empty;
    private string? _restoreScriptPath;

    public LeanPageViewModel(
        ISystemQuery query,
        ComponentService service,
        RestorePointCoordinator restore,
        IUserPrompt prompt,
        AppState state,
        string machineDirectory,
        string userDirectory,
        string windowsDirectory)
    {
        _query = query;
        _service = service;
        _restore = restore;
        _prompt = prompt;
        _state = state;
        _machineDirectory = machineDirectory;
        _userDirectory = userDirectory;
        _windowsDirectory = windowsDirectory;
        RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(), _ => !_isBusy);
        ApplyCommand = new AsyncRelayCommand(_ => ApplyAsync(), _ => !_isBusy && _state.IsTechnicalMode && _plan.ChangeCount > 0);
        SelectLevelCommand = new RelayCommand(p =>
        {
            _level = Enum.Parse<LeanLevel>((string)p!);
            NotifyLevel();
            Rebuild();
        });
        OpenRestoreFolderCommand = new RelayCommand(_ => OpenRestoreFolder(), _ => _restoreScriptPath is not null);
        _state.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppState.IsTechnicalMode))
            {
                OnPropertyChanged(nameof(IsTechnical));
                OnPropertyChanged(nameof(IsBasic));
                CommandManager.InvalidateRequerySuggested();
            }
        };
    }

    public override string Key => "lean";

    public ICommand RefreshCommand { get; }

    public ICommand ApplyCommand { get; }

    public ICommand SelectLevelCommand { get; }

    public ICommand OpenRestoreFolderCommand { get; }

    public ObservableCollection<ThirdPartyItemViewModel> ThirdParty { get; } = [];

    public ObservableCollection<LeanPlanRowViewModel> PlanRows { get; } = [];

    public bool IsTechnical => _state.IsTechnicalMode;

    public bool IsBasic => !_state.IsTechnicalMode;

    public bool IsLight => _level == LeanLevel.Light;

    public bool IsBalanced => _level == LeanLevel.Balanced;

    public bool IsExtreme => _level == LeanLevel.Extreme;

    public string LevelDescription => _level switch
    {
        LeanLevel.Light => "Leve: só atualizadores e serviços de entrega, que passam a ligar apenas quando precisam. Risco mínimo.",
        LeanLevel.Balanced => "Equilibrado: inclui o Leve e tira o que a maioria das pessoas não usa (compartilhamento de arquivos, localização, rastreio).",
        _ => "Extremo: inclui os anteriores e desativa de vez busca/indexação, SysMain e, sem impressora, o spooler. Máxima redução de memória; pode deixar a busca do Windows mais lenta.",
    };

    public string DiagnosticText
    {
        get => _diagnosticText;
        private set => SetProperty(ref _diagnosticText, value);
    }

    public string PlanSummary
    {
        get => _planSummary;
        private set => SetProperty(ref _planSummary, value);
    }

    public string ResultText
    {
        get => _resultText;
        private set
        {
            if (SetProperty(ref _resultText, value))
            {
                OnPropertyChanged(nameof(HasResult));
            }
        }
    }

    public bool HasResult => _resultText.Length > 0;

    public bool HasRestoreScript => _restoreScriptPath is not null;

    public bool HasThirdParty => ThirdParty.Count > 0;

    public override void OnShown()
    {
        if (!_loaded)
        {
            _ = LoadAsync();
        }
    }

    public static string FormatMemory(long? bytes) =>
        bytes is null or <= 0 ? "—" : $"{Math.Max(1, bytes.Value / (1024 * 1024))} MB";

    private void NotifyLevel()
    {
        OnPropertyChanged(nameof(IsLight));
        OnPropertyChanged(nameof(IsBalanced));
        OnPropertyChanged(nameof(IsExtreme));
        OnPropertyChanged(nameof(LevelDescription));
    }

    private async Task LoadAsync()
    {
        _isBusy = true;
        CommandManager.InvalidateRequerySuggested();
        DiagnosticText = "Lendo os serviços do Windows…";
        try
        {
            var (inventory, printer) = await Task.Run(() =>
                (new ServiceInventoryService(_query).Read(), PrinterCheck.HasRealPrinter(_query)));
            _inventory = inventory;
            _hasRealPrinter = printer;
            _loaded = true;

            var running = inventory.Count(s => s.IsRunning);
            var auto = inventory.Count(s => s.StartMode == ServiceStartMode.Auto && !s.ExecutablePath.IsNullOrEmpty());
            var candidates = ThirdPartyServices.Find(inventory, _windowsDirectory);
            ThirdParty.Clear();
            foreach (var candidate in candidates)
            {
                ThirdParty.Add(new ThirdPartyItemViewModel(candidate, Rebuild));
            }

            OnPropertyChanged(nameof(HasThirdParty));
            DiagnosticText = $"{running} serviços rodando agora, {auto} configurados para iniciar sozinhos e {candidates.Count} de programas de terceiros que você pode revisar.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            DiagnosticText = "Não foi possível ler os serviços: " + ex.Message;
        }
        finally
        {
            _isBusy = false;
            Rebuild();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void Rebuild()
    {
        var chosen = ThirdParty.Where(t => t.IsSelected).Select(t => t.Candidate).ToList();
        _plan = LeanPlanner.Build(_inventory, LeanCatalog.UpTo(_level), chosen, _hasRealPrinter);

        PlanRows.Clear();
        foreach (var item in _plan.Items.Where(i => i.WillChange || i.Decision.Verdict == PlanVerdict.Blocked))
        {
            PlanRows.Add(new LeanPlanRowViewModel(
                item.Component.Name,
                VerdictText(item),
                item.Decision.Reason ?? string.Empty,
                FormatMemory(item.EstimatedBytes),
                item.WillChange));
        }

        var already = _plan.Items.Count(i => i.Decision.Verdict is PlanVerdict.AlreadyDone or PlanVerdict.NotPresent);
        PlanSummary = _plan.ChangeCount == 0
            ? "Nada a fazer neste nível: o computador já está assim ou os itens não existem aqui."
            : $"{_plan.ChangeCount} serviço(s) serão alterados; até {FormatMemory(_plan.EstimatedBytes)} de memória deixam de ser usados agora. {already} já estavam assim ou não existem neste PC.";
        CommandManager.InvalidateRequerySuggested();
    }

    private static string VerdictText(LeanPlanItem item) => item.Decision.Verdict switch
    {
        PlanVerdict.Apply when item.Decision.Effective == PlannedStart.Manual => "Passa para manual (liga só quando precisar)",
        PlanVerdict.Apply => "Será desativado",
        PlanVerdict.DowngradedToManual => "Passa para manual (outro serviço depende dele)",
        PlanVerdict.Blocked => "Mantido como está",
        PlanVerdict.AlreadyDone => "Já está assim",
        _ => "Não existe neste PC",
    };

    private async Task ApplyAsync()
    {
        var items = _plan.ToApply.ToList();
        if (items.Count == 0)
        {
            return;
        }

        var message = $"Vou alterar {items.Count} serviço(s) para o nível “{LevelName()}”, liberando até {FormatMemory(_plan.EstimatedBytes)} de memória.\n\n" +
                      "Antes disso, será criado um ponto de restauração do Windows e um arquivo Restaurar.cmd que desfaz tudo (funciona até no Modo Seguro). " +
                      "As mudanças valem por completo após reiniciar o computador.\n\nContinuar?";
        if (!_prompt.Confirm("Modo Extremo", message))
        {
            return;
        }

        _isBusy = true;
        CommandManager.InvalidateRequerySuggested();
        var ok = 0;
        var failures = new List<string>();
        try
        {
            var restorePoint = await _restore.CreateAsync();
            if (!restorePoint.Success &&
                !_prompt.Confirm("Ponto de restauração", $"{restorePoint.Message}\n\nSem o ponto de restauração você ainda terá o Restaurar.cmd. Continuar mesmo assim?"))
            {
                return;
            }

            foreach (var item in items)
            {
                ComponentResult result;
                try
                {
                    result = await _service.ApplyAsync(item.Component);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException or InvalidOperationException)
                {
                    result = new ComponentResult(false, ex.Message);
                }

                if (result.Success)
                {
                    ok++;
                }
                else
                {
                    failures.Add($"{item.Component.Name}: {result.Message}");
                }
            }

            WriteRestoreScript(items.Select(i => i.Component));
        }
        finally
        {
            _isBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }

        ResultText = failures.Count == 0
            ? $"Pronto: {ok} serviço(s) alterados. Reinicie o computador para concluir."
            : $"{ok} alterado(s), {failures.Count} não puderam ser alterados:\n" + string.Join("\n", failures);
        _state.Say(failures.Count == 0 ? "Modo Extremo aplicado. Reinicie para concluir." : "Modo Extremo aplicado com avisos.");
        _state.NotifyStateChanged();
        await LoadAsync();
    }

    private string LevelName() => _level switch
    {
        LeanLevel.Light => "Leve",
        LeanLevel.Balanced => "Equilibrado",
        _ => "Extremo",
    };

    private void WriteRestoreScript(IEnumerable<ManagedComponent> applied)
    {
        var components = applied.Concat(ComponentCatalog.All).DistinctBy(c => c.Id).ToList();
        var script = RestoreScriptWriter.Build(components, _service.SavedOriginals(), DateTime.Now);
        foreach (var directory in new[] { _machineDirectory, _userDirectory })
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "Restaurar.cmd");
                File.WriteAllText(path, script, System.Text.Encoding.ASCII);
                if (directory == _userDirectory)
                {
                    _restoreScriptPath = path;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Uma das cópias pode falhar (pasta protegida); a outra basta.
            }
        }

        OnPropertyChanged(nameof(HasRestoreScript));
        CommandManager.InvalidateRequerySuggested();
    }

    private void OpenRestoreFolder()
    {
        if (_restoreScriptPath is null)
        {
            return;
        }

        var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        info.ArgumentList.Add("/select," + _restoreScriptPath);
        Process.Start(info);
    }
}

internal static class StringExtensions
{
    public static bool IsNullOrEmpty(this string? value) => string.IsNullOrEmpty(value);
}
