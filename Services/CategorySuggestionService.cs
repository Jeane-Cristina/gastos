using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GastosApi.Data;
using Microsoft.EntityFrameworkCore;

namespace GastosApi.Services;

/// <summary>
/// Sugere a categoria dos gastos importados, em três passos (decisão tirada da avaliação da Fase 1):
///
/// 1. HISTÓRICO IGUAL: a mesma loja já apareceu antes (comparando sem acento, sem "Parcela x/y"
///    e sem prefixo de maquininha). Usa a categoria que o usuário mais usou para ela. Sem IA.
/// 2. IA (gastos-ai): para o que sobrou, se a chave GastosAi:UsarNaCategorizacao estiver ligada.
///    Manda as categorias do usuário e exemplos do histórico dele.
/// 3. HISTÓRICO PARECIDO: o jeito antigo ("uma descrição contém a outra"), só como plano B
///    quando a IA está desligada, sem consentimento, no limite ou fora do ar.
///    Na avaliação ele acertou bem menos que a IA, por isso ficou por último.
/// </summary>
public class CategorySuggestionService
{
    public const string OrigemHistorico = "historico";
    public const string OrigemIa = "ia";
    public const string OrigemHistoricoParecido = "historico_parecido";

    private const int TamanhoDoLote = 10;           // a avaliação mostrou que lotes menores respondem mais rápido
    private const int LotesAoMesmoTempo = 3;        // não dispara tudo de uma vez no plano gratuito
    private const int MaximoDeCategorias = 60;      // limites aceitos pela rota /categorizar
    private const int MaximoDeExemplos = 60;
    private const int ExemplosPorCategoria = 2;
    private const int MaximoDeGruposSemCategoria = 100;

    // "Não Sei" e "Não Categorizado" não são categorias de verdade: nunca viram sugestão nem exemplo.
    private static readonly HashSet<string> SemResposta = new() { "naosei", "naocategorizado" };

    // Prefixos de maquininha/app ("Ifd*" = iFood, "Mp *" = Mercado Pago...), já sem acento e pontuação.
    private static readonly string[] Prefixos =
    {
        "valoriltda", "market4u", "ipagpa", "jimcom", "cappta", "infpay", "shopee", "valori",
        "spiti", "ifd", "weq", "hna", "bpg", "mp", "dl", "zp",
    };

    private static readonly Regex Parcela = new(@"\s*-\s*Parcela\s+\d+/\d+\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex NumeroFinal = new(@"\*\d+$");

    private readonly AppDbContext _context;
    private readonly GastosAiClient _gastosAi;
    private readonly IConfiguration _config;
    private readonly ILogger<CategorySuggestionService> _logger;

    public CategorySuggestionService(
        AppDbContext context,
        GastosAiClient gastosAi,
        IConfiguration config,
        ILogger<CategorySuggestionService> logger)
    {
        _context = context;
        _gastosAi = gastosAi;
        _config = config;
        _logger = logger;
    }

    public static bool SemCategoria(string? categoria) =>
        string.IsNullOrWhiteSpace(categoria) || SemResposta.Contains(ChaveTexto(categoria));

    public async Task<List<Dtos.UncategorizedGroupDto>> SuggestForUncategorizedAsync(int userId, CancellationToken ct = default)
    {
        var gastos = await _context.Expenses
            .Where(e => e.UserId == userId)
            .Select(e => new { e.Id, e.Description, e.Category, e.Amount, e.Date })
            .ToListAsync(ct);

        var grupos = gastos
            .Where(e => SemCategoria(e.Category) && !string.IsNullOrWhiteSpace(e.Description))
            .GroupBy(e => e.Description.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Sum(e => e.Amount))
            .Take(MaximoDeGruposSemCategoria)
            .ToList();

        if (grupos.Count == 0) return new();

        var sugestoes = await SuggestAsync(userId, grupos.Select(g => g.Key).ToList(), ct);

        return grupos.Zip(sugestoes, (g, s) => new Dtos.UncategorizedGroupDto
        {
            Description = g.Key,
            Count = g.Count(),
            Total = g.Sum(e => e.Amount),
            LastDate = g.Max(e => e.Date),
            ExpenseIds = g.Select(e => e.Id).ToList(),
            SuggestedCategory = s.SuggestedCategory,
            Confidence = s.Confidence,
            Source = s.Source,
            AutoApply = s.AutoApply,
        }).ToList();
    }

    public async Task<List<Dtos.CategorySuggestionResult>> SuggestAsync(
        int userId, List<string> descriptions, CancellationToken ct = default)
    {
        var history = await _context.Expenses
            .Where(e => e.UserId == userId)
            .Select(e => new HistoricoItem(e.Description, e.Category))
            .ToListAsync(ct);

        var historicoReal = history.Where(h => !SemResposta.Contains(ChaveTexto(h.Category))).ToList();

        // Passo 1: histórico igual
        var porChave = historicoReal
            .GroupBy(h => ChaveComparacao(h.Description))
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => CategoriaMaisUsada(g));

        var results = descriptions.Select(desc =>
        {
            var chave = ChaveComparacao(desc);
            return porChave.TryGetValue(chave, out var categoria)
                ? new Dtos.CategorySuggestionResult
                {
                    Description = desc, SuggestedCategory = categoria, Confidence = 1.0,
                    Source = OrigemHistorico, AutoApply = true,
                }
                : new Dtos.CategorySuggestionResult { Description = desc };
        }).ToList();

        var pendentes = results.Where(r => r.SuggestedCategory == null).ToList();
        if (pendentes.Count == 0) return results;

        // Passo 2: IA
        var sugestoesIa = await SugerirComIaAsync(userId, pendentes.Select(p => p.Description), historicoReal, ct);
        if (sugestoesIa != null)
        {
            var confiancaMinima = ConfiancaMinima();
            foreach (var r in pendentes)
            {
                if (sugestoesIa.TryGetValue(ChaveTexto(r.Description), out var s) && s.Categoria != null)
                {
                    r.SuggestedCategory = s.Categoria;
                    r.Confidence = s.Confianca;
                    r.Source = OrigemIa;
                    r.AutoApply = s.Confianca >= confiancaMinima;
                }
            }
            // Com a IA funcionando, o que ela não soube fica em branco: o "parecido" erra mais que ela.
            return results;
        }

        // Passo 3: histórico parecido (plano B)
        foreach (var r in pendentes)
        {
            var match = historicoReal
                .Where(h => r.Description.Contains(h.Description, StringComparison.OrdinalIgnoreCase)
                         || h.Description.Contains(r.Description, StringComparison.OrdinalIgnoreCase))
                .Where(h => h.Description.Trim().Length >= 3)
                .GroupBy(h => h.Category)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();

            if (match != null)
            {
                r.SuggestedCategory = match.Key;
                r.Source = OrigemHistoricoParecido;
                r.AutoApply = false;
            }
        }

        return results;
    }

    /// <summary>
    /// Chama o gastos-ai em lotes. Devolve null quando a IA não pode ser usada
    /// (desligada, sem consentimento, limite diário ou fora do ar): aí entra o plano B.
    /// </summary>
    private async Task<Dictionary<string, SugestaoCategoriaIa>?> SugerirComIaAsync(
        int userId, IEnumerable<string> descricoes, List<HistoricoItem> historico, CancellationToken ct)
    {
        if (!_config.GetValue("GastosAi:UsarNaCategorizacao", false)) return null;

        var categorias = historico
            .GroupBy(h => h.Category)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .Take(MaximoDeCategorias)
            .ToList();
        if (categorias.Count == 0) return null; // usuário novo, sem categorias: não há entre o que escolher

        var exemplos = historico
            .GroupBy(h => h.Category)
            .SelectMany(g => g
                .GroupBy(h => h.Description.Trim())
                .OrderByDescending(d => d.Count())
                .Take(ExemplosPorCategoria)
                .Select(d => new ExemploCategoriaIa(d.Key, g.Key)))
            .Take(MaximoDeExemplos)
            .ToList();

        // A mesma descrição repetida no extrato vai uma vez só
        var unicas = descricoes
            .GroupBy(ChaveTexto)
            .Select(g => g.First())
            .ToList();

        var lotes = unicas.Chunk(TamanhoDoLote).ToList();
        using var vagas = new SemaphoreSlim(LotesAoMesmoTempo);

        try
        {
            var respostas = await Task.WhenAll(lotes.Select(async lote =>
            {
                await vagas.WaitAsync(ct);
                try
                {
                    return await _gastosAi.CategorizarAsync(userId, lote, categorias, exemplos, ct);
                }
                finally
                {
                    vagas.Release();
                }
            }));

            var sugestoes = new Dictionary<string, SugestaoCategoriaIa>();
            foreach (var item in respostas.SelectMany(r => r.Itens))
                sugestoes.TryAdd(ChaveTexto(item.Descricao), item);
            return sugestoes;
        }
        catch (Exception ex) when (ex is GastosAiConsentimentoException
                                       or GastosAiLimiteException
                                       or GastosAiIndisponivelException)
        {
            // A importação nunca pode quebrar por causa da IA.
            _logger.LogWarning("Categorização sem IA para o usuário {UserId}: {Motivo}", userId, ex.Message);
            return null;
        }
    }

    private double ConfiancaMinima() =>
        _config.GetValue("GastosAi:ConfiancaMinimaCategorizacao", 0.9);

    private static string CategoriaMaisUsada(IEnumerable<HistoricoItem> itens) =>
        itens.GroupBy(h => h.Category)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .First().Key;

    /// <summary>Sem acento, minúsculo, só letras e números: "Alimentação (Lazer)" → "alimentacaolazer".</summary>
    public static string ChaveTexto(string texto)
    {
        var decomposto = texto.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposto.Length);
        foreach (var c in decomposto)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Chave para reconhecer a mesma loja: tira "- Parcela 2/3", números finais ("*672113")
    /// e o prefixo de maquininha. "Mp *Enio" e "Enio" viram a mesma chave.
    /// </summary>
    public static string ChaveComparacao(string descricao)
    {
        var limpa = NumeroFinal.Replace(Parcela.Replace(descricao.Trim(), ""), "").Trim();
        var chave = ChaveTexto(limpa);
        foreach (var prefixo in Prefixos) // do mais longo para o mais curto
        {
            if (chave.StartsWith(prefixo) && chave.Length > prefixo.Length + 3)
                return chave[prefixo.Length..];
        }
        return chave;
    }

    private sealed record HistoricoItem(string Description, string Category);
}
