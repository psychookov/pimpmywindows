using PimpMyWindows.Core.Components;
using PimpMyWindows.Core.Tweaks;

namespace PimpMyWindows.Core.Lean;

public enum LeanLevel
{
    /// <summary>Quase sem risco: atualizadores e serviços de entrega que podem ligar só quando precisam.</summary>
    Light,

    /// <summary>Tira o que a maioria das pessoas não usa. Pode afetar recursos específicos.</summary>
    Balanced,

    /// <summary>Redução máxima, para PCs com pouca memória. Desativa de vez o que dá, sempre depois de conferir dependências.</summary>
    Extreme,
}

public enum LeanCondition
{
    None,

    /// <summary>Só se o computador não tiver nenhuma impressora de verdade instalada.</summary>
    NoPrinter,
}

/// <summary>Uma regra: qual serviço, para qual modo, a partir de qual nível e por quê.</summary>
public sealed record LeanRule(
    string ServiceName,
    string Name,
    string Why,
    LeanLevel Level,
    PlannedStart Start,
    bool AllowManualFallback = true,
    LeanCondition Condition = LeanCondition.None,
    string? Warning = null,
    RiskLevel Risk = RiskLevel.Moderate);

/// <summary>
/// Lista fechada de serviços do Windows e de programas comuns que o Modo Extremo pode reduzir.
/// Cada item explica o motivo, e o validador de dependências ainda confere tudo antes de qualquer mudança.
/// </summary>
public static class LeanCatalog
{
    public static IReadOnlyList<LeanRule> Rules { get; } =
    [
        // ---------- Leve: Manual, risco muito baixo ----------
        new("DoSvc", "Otimização de Entrega",
            "Deixa de enviar partes das atualizações para outros computadores na internet. As atualizações continuam funcionando normalmente.",
            LeanLevel.Light, PlannedStart.Manual, Risk: RiskLevel.Safe),
        new("TrkWks", "Cliente de rastreamento de links",
            "Rastreia atalhos de arquivos entre computadores de uma rede de empresa. Em casa não faz nada.",
            LeanLevel.Light, PlannedStart.Manual, Risk: RiskLevel.Safe),
        new("PcaSvc", "Assistente de compatibilidade de programas",
            "Avisa sobre programas antigos incompatíveis. Passa a ligar só quando precisa.",
            LeanLevel.Light, PlannedStart.Manual, Risk: RiskLevel.Safe),
        new("edgeupdate", "Atualizador do Edge",
            "O Edge continua se atualizando: a tarefa dele liga o serviço quando é hora, e ele não precisa ficar ligado o tempo todo.",
            LeanLevel.Light, PlannedStart.Manual),
        new("edgeupdatem", "Atualizador do Edge (manutenção)",
            "Mesmo caso do atualizador do Edge: liga só quando há atualização.",
            LeanLevel.Light, PlannedStart.Manual),
        new("gupdate", "Atualizador do Google",
            "Atualizações do Chrome e outros programas do Google continuam, ligando só quando necessário.",
            LeanLevel.Light, PlannedStart.Manual),
        new("gupdatem", "Atualizador do Google (manutenção)",
            "Mesmo caso do atualizador do Google.",
            LeanLevel.Light, PlannedStart.Manual),
        new("AdobeARMservice", "Atualizador da Adobe",
            "Verifica atualizações de programas da Adobe. Liga só quando preciso.",
            LeanLevel.Light, PlannedStart.Manual),

        // ---------- Equilibrado: Manual, pode afetar um recurso específico ----------
        new("CDPSvc", "Plataforma de dispositivos conectados",
            "Usada por compartilhamento por proximidade e integração com o celular. Se você não usa, não precisa ficar ligada.",
            LeanLevel.Balanced, PlannedStart.Manual,
            Warning: "Compartilhamento por proximidade e a integração com o celular podem demorar para iniciar."),
        new("DPS", "Serviço de política de diagnóstico",
            "Sustenta as soluções automáticas de problemas do Windows. Passa a ligar só quando o diagnóstico é usado.",
            LeanLevel.Balanced, PlannedStart.Manual),
        new("LanmanServer", "Servidor (compartilhamento de pastas e impressoras)",
            "Permite que outros computadores acessem suas pastas e impressoras. Em PC doméstico sem compartilhamento é só superfície de ataque e memória.",
            LeanLevel.Balanced, PlannedStart.Manual,
            Warning: "Se você compartilha pastas ou impressoras pela rede, elas podem não responder até o serviço ser ligado."),

        // ---------- Extremo: Desativado, para PCs com pouca memória ----------
        new("WSearch", "Indexação de pesquisa do Windows",
            "Mantém um índice dos seus arquivos para a busca ser rápida. Consome memória e disco; sem ele a busca fica mais lenta, mas continua funcionando.",
            LeanLevel.Extreme, PlannedStart.Disabled,
            Warning: "A pesquisa de arquivos e do Menu Iniciar fica mais lenta, e o Outlook pode perder a busca instantânea."),
        new("Spooler", "Fila de impressão (só se não houver impressora)",
            "Gerencia impressoras. Se o computador não tem nenhuma impressora de verdade, o serviço só ocupa memória.",
            LeanLevel.Extreme, PlannedStart.Disabled, Condition: LeanCondition.NoPrinter,
            Warning: "Se você conectar uma impressora depois, restaure este item antes."),
        new("SysMain", "SysMain (Superfetch)",
            "Pré-carrega programas na memória. Em computador com SSD o ganho é pequeno e ele ocupa memória e disco.",
            LeanLevel.Extreme, PlannedStart.Disabled,
            Warning: "Em computador com HDD (disco mecânico) pode deixar a abertura dos programas mais lenta."),
        new("DiagTrack", "Telemetria (Experiências do Usuário Conectado)",
            "Coleta e envia dados de diagnóstico à Microsoft.",
            LeanLevel.Light, PlannedStart.Disabled),
        new("MapsBroker", "Mapas baixados",
            "Atualiza mapas offline em segundo plano. Se você não usa o app Mapas, só gasta rede e memória.",
            LeanLevel.Light, PlannedStart.Disabled, Risk: RiskLevel.Safe),
        new("lfsvc", "Serviço de localização",
            "Informa onde o computador está aos aplicativos.",
            LeanLevel.Balanced, PlannedStart.Disabled,
            Warning: "Clima, mapas e “encontrar meu dispositivo” perdem a localização automática."),
    ];

    /// <summary>Todas as regras até o nível pedido (cada nível inclui os anteriores).</summary>
    public static IReadOnlyList<LeanRule> UpTo(LeanLevel level) => Rules.Where(r => r.Level <= level).ToList();

    public static ManagedComponent ToComponent(LeanRule rule)
    {
        // Se o serviço já existe no catálogo de Serviços e tarefas, reaproveita o item (e o mesmo "Restaurar").
        var existing = ComponentCatalog.All.FirstOrDefault(c =>
            c.Kind == ComponentKind.Service && c.Target.Equals(rule.ServiceName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && rule.Start == PlannedStart.Disabled)
        {
            return existing;
        }

        return new ManagedComponent(
            "lean." + rule.ServiceName.ToLowerInvariant().Replace('_', '-'),
            ComponentKind.Service,
            rule.ServiceName,
            rule.Name,
            rule.Why,
            rule.Why,
            rule.Risk,
            UserMode.Technical,
            ServiceStartType.Auto,
            rule.Warning,
            RestartRequirement.Restart,
            rule.Start == PlannedStart.Manual ? ServiceStartType.Manual : ServiceStartType.Disabled);
    }
}
