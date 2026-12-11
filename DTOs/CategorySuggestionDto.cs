namespace GastosApi.Dtos;

public class CategorySuggestionRequest
{
    public List<string> Descriptions { get; set; } = new();
}

public class CategorySuggestionResult
{
    public string Description { get; set; } = string.Empty;
    public string? SuggestedCategory { get; set; }

    /// <summary>0 a 1. Histórico igual = 1; IA = a confiança que o modelo declarou.</summary>
    public double? Confidence { get; set; }

    /// <summary>De onde veio a sugestão: "historico", "ia" ou "historico_parecido".</summary>
    public string? Source { get; set; }

    /// <summary>
    /// true = pode preencher a categoria sozinho (histórico igual ou IA com confiança alta).
    /// false = mostrar só como sugestão, para o usuário confirmar.
    /// </summary>
    public bool AutoApply { get; set; }
}

/// <summary>O que o front manda ao confirmar a importação: sugerido x escolhido.</summary>
public class CategorySuggestionFeedbackDto
{
    public List<CategorySuggestionFeedbackItem> Items { get; set; } = new();
}

public class CategorySuggestionFeedbackItem
{
    public string Description { get; set; } = string.Empty;
    public string? SuggestedCategory { get; set; }
    public string ChosenCategory { get; set; } = string.Empty;
    public double? Confidence { get; set; }
    public string Source { get; set; } = string.Empty;
}

public class UncategorizedGroupDto
{
    public string Description { get; set; } = string.Empty;
    public int Count { get; set; }
    public decimal Total { get; set; }
    public DateTime LastDate { get; set; }
    public List<int> ExpenseIds { get; set; } = new();
    public string? SuggestedCategory { get; set; }
    public double? Confidence { get; set; }
    public string? Source { get; set; }
    public bool AutoApply { get; set; }
}

public class ApplyCategoriesRequest
{
    public List<ApplyCategoryItem> Items { get; set; } = new();
}

public class ApplyCategoryItem
{
    public List<int> ExpenseIds { get; set; } = new();
    public string Category { get; set; } = string.Empty;
}
