using System.Net;
using System.Text;
using System.Text.Json;
using GastosApi.Data;
using GastosApi.Models;
using GastosApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GastosApi.Tests;

/// <summary>
/// Sugestão de categoria: histórico igual → IA (gastos-ai) → histórico parecido (plano B).
/// O gastos-ai é simulado com um HttpMessageHandler falso: nenhum teste chama a IA de verdade.
/// </summary>
public class CategorySuggestionServiceTests
{
    private const int User = 1;

    /// <summary>Faz o papel do gastos-ai: guarda os pedidos e responde o que o teste mandar.</summary>
    private sealed class GastosAiFalso : HttpMessageHandler
    {
        public List<JsonElement> Pedidos { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string? CorpoErro { get; set; }

        // descrição -> (categoria, confiança) que a "IA" devolve
        public Dictionary<string, (string? Categoria, double Confianca)> Respostas { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var corpo = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
            lock (Pedidos) Pedidos.Add(corpo);

            if (Status != HttpStatusCode.OK)
                return new HttpResponseMessage(Status) { Content = new StringContent(CorpoErro ?? "{}") };

            var itens = corpo.GetProperty("descricoes").EnumerateArray().Select(d =>
            {
                var descricao = d.GetString()!;
                var (categoria, confianca) = Respostas.TryGetValue(descricao, out var r) ? r : (null, 0.0);
                return new { descricao, categoria, confianca };
            });
            var json = JsonSerializer.Serialize(new { itens, modelo = "modelo-falso", usou_reserva = false });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    private readonly AppDbContext _context = TestDbContextFactory.Create();
    private readonly GastosAiFalso _ia = new();

    private CategorySuggestionService Criar(bool usarIa = true)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GastosAi:BaseUrl"] = "http://gastos-ai.test",
            ["GastosAi:ChaveInterna"] = "chave-de-teste",
            ["GastosAi:UsarNaCategorizacao"] = usarIa.ToString(),
            ["GastosAi:ConfiancaMinimaCategorizacao"] = "0.9",
        }).Build();
        var cliente = new GastosAiClient(new HttpClient(_ia), config);
        return new CategorySuggestionService(_context, cliente, config, NullLogger<CategorySuggestionService>.Instance);
    }

    private void Historico(params (string Descricao, string Categoria)[] gastos)
    {
        foreach (var (descricao, categoria) in gastos)
        {
            _context.Expenses.Add(new Expense
            {
                UserId = User, Description = descricao, Category = categoria, Amount = 10m,
                Date = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            });
        }
        _context.SaveChanges();
    }

    [Theory]
    [InlineData("Havan Goiania - Parcela 3/4", "Havan Goiania - Parcela 1/4")]
    [InlineData("Mp *Enio", "Enio")]
    [InlineData("Market4u*Compra*672113", "Market4u*Compra*680383")]
    [InlineData("Ifd*Wms Supermercados", "WMS SUPERMERCADOS")]
    [InlineData("Alimentação", "alimentacao")]
    public void ChaveComparacao_ReconheceAMesmaLoja(string a, string b)
    {
        Assert.Equal(CategorySuggestionService.ChaveComparacao(a), CategorySuggestionService.ChaveComparacao(b));
    }

    [Fact]
    public async Task HistoricoIgual_PreencheSemChamarAIa()
    {
        Historico(("Havan Goiania - Parcela 1/4", "Necessidade Do Mês"), ("Havan Goiania - Parcela 2/4", "Necessidade Do Mês"));

        var r = Assert.Single(await Criar().SuggestAsync(User, new() { "Havan Goiania - Parcela 3/4" }));

        Assert.Equal("Necessidade Do Mês", r.SuggestedCategory);
        Assert.Equal(CategorySuggestionService.OrigemHistorico, r.Source);
        Assert.True(r.AutoApply);
        Assert.Empty(_ia.Pedidos);
    }

    [Fact]
    public async Task HistoricoIgual_UsaACategoriaMaisUsadaEIgnoraNaoSei()
    {
        Historico(("Autobrasil", "Estacionamento"), ("Autobrasil", "Estacionamento"),
                  ("Autobrasil", "Alimentação (Lazer)"), ("Autobrasil", "Não Sei"), ("Autobrasil", "Não Sei"), ("Autobrasil", "Não Sei"));

        var r = Assert.Single(await Criar().SuggestAsync(User, new() { "Autobrasil" }));

        Assert.Equal("Estacionamento", r.SuggestedCategory);
    }

    [Fact]
    public async Task LojaNova_VaiParaAIaComCategoriasEExemplosDoUsuario()
    {
        Historico(("Posto Hum", "Gasolina"), ("Supermercados Brasil", "Alimentação"), ("Dgg", "Não Sei"));
        _ia.Respostas["Petromix"] = ("Gasolina", 0.95);
        _ia.Respostas["Big Lar"] = ("Presentes", 0.6);

        var resultado = await Criar().SuggestAsync(User, new() { "Petromix", "Big Lar", "Dgg" });

        var pedido = Assert.Single(_ia.Pedidos);
        var categorias = pedido.GetProperty("categorias").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Equal(new[] { "Alimentação", "Gasolina" }, categorias.OrderBy(c => c));  // "Não Sei" fica de fora
        Assert.Equal(2, pedido.GetProperty("exemplos").GetArrayLength());

        Assert.Equal(("Gasolina", CategorySuggestionService.OrigemIa, true),
            (resultado[0].SuggestedCategory, resultado[0].Source, resultado[0].AutoApply));
        Assert.Equal(("Presentes", false), (resultado[1].SuggestedCategory, resultado[1].AutoApply)); // confiança baixa
        Assert.Null(resultado[2].SuggestedCategory); // a IA não soube: fica em branco
    }

    [Fact]
    public async Task ComIaFuncionando_NaoUsaOHistoricoParecido()
    {
        Historico(("Drogaria Sao Paulo", "Lazer"));
        _ia.Respostas["Drogaria Sao Paulo Centro"] = ("Lazer", 0.5);

        var r = Assert.Single(await Criar().SuggestAsync(User, new() { "Drogaria Sao Paulo Centro" }));

        Assert.Equal(CategorySuggestionService.OrigemIa, r.Source);
    }

    [Fact]
    public async Task DescricoesRepetidasVaoUmaVezSo_EmLotesDeDez()
    {
        Historico(("Posto Hum", "Gasolina"));
        var descricoes = Enumerable.Range(1, 25).Select(i => $"Loja {i}").Concat(new[] { "Loja 1", "LOJA 2" }).ToList();

        var resultado = await Criar().SuggestAsync(User, descricoes);

        Assert.Equal(27, resultado.Count);
        Assert.Equal(3, _ia.Pedidos.Count); // 25 únicas em lotes de 10
        Assert.Equal(25, _ia.Pedidos.Sum(p => p.GetProperty("descricoes").GetArrayLength()));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{\"codigo\":\"consentimento_necessario\"}")]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    public async Task SemIa_UsaOHistoricoParecidoComoPlanoB(HttpStatusCode status, string corpo)
    {
        Historico(("Duo Gelatto", "Alimentação (Lazer)"));
        _ia.Status = status;
        _ia.CorpoErro = corpo;

        var r = Assert.Single(await Criar().SuggestAsync(User, new() { "Weq*Duo Gelatto Shopping" }));

        Assert.Equal("Alimentação (Lazer)", r.SuggestedCategory);
        Assert.Equal(CategorySuggestionService.OrigemHistoricoParecido, r.Source);
        Assert.False(r.AutoApply);
    }

    [Fact]
    public async Task ComAChaveDesligada_NaoChamaAIa()
    {
        Historico(("Duo Gelatto", "Alimentação (Lazer)"));

        var r = Assert.Single(await Criar(usarIa: false).SuggestAsync(User, new() { "Loja Nova" }));

        Assert.Null(r.SuggestedCategory);
        Assert.Empty(_ia.Pedidos);
    }

    [Fact]
    public async Task GastosSemCategoria_AgrupaPorDescricaoESugere()
    {
        Historico(("Posto Hum", "Gasolina"), ("Dgg", "Não Sei"), ("DGG", "Não Categorizado"), ("Dgg", "Não Sei"),
                  ("Petromix", "Não Sei"), ("Supermercados Brasil", "Alimentação"));
        _ia.Respostas["Dgg"] = ("Alimentação", 0.6);
        _ia.Respostas["Petromix"] = ("Gasolina", 0.95);

        var grupos = await Criar().SuggestForUncategorizedAsync(User);

        Assert.Equal(2, grupos.Count);
        var dgg = grupos[0];
        Assert.Equal(3, dgg.Count);
        Assert.Equal(30m, dgg.Total);
        Assert.Equal(3, dgg.ExpenseIds.Count);
        Assert.Equal(("Alimentação", false), (dgg.SuggestedCategory, dgg.AutoApply));
        Assert.Equal(("Petromix", "Gasolina", true), (grupos[1].Description, grupos[1].SuggestedCategory, grupos[1].AutoApply));
    }

    [Fact]
    public async Task GastosSemCategoria_SemNenhum_NaoChamaAIa()
    {
        Historico(("Posto Hum", "Gasolina"));

        Assert.Empty(await Criar().SuggestForUncategorizedAsync(User));
        Assert.Empty(_ia.Pedidos);
    }

    [Theory]
    [InlineData("Não Sei", true)]
    [InlineData("nao categorizado", true)]
    [InlineData("  ", true)]
    [InlineData("Lazer", false)]
    public void SemCategoria_ReconheceAsCategoriasVazias(string categoria, bool esperado)
    {
        Assert.Equal(esperado, CategorySuggestionService.SemCategoria(categoria));
    }
}
