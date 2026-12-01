using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace GastosApi.Services;

/// <summary>
/// Resposta do gastos-ai. Os nomes em snake_case são os do JSON que o FastAPI devolve.
/// </summary>
public record RespostaIa(
    [property: JsonPropertyName("texto")] string Texto,
    [property: JsonPropertyName("modelo")] string Modelo,
    [property: JsonPropertyName("tokens_entrada")] int TokensEntrada,
    [property: JsonPropertyName("tokens_saida")] int TokensSaida,
    [property: JsonPropertyName("latencia_ms")] int LatenciaMs,
    [property: JsonPropertyName("tentativas")] int Tentativas,
    [property: JsonPropertyName("usou_reserva")] bool UsouReserva);

/// <summary>O gastos-ai disse que a IA está indisponível (503), não respondeu a tempo ou não está configurado.</summary>
public class GastosAiIndisponivelException : Exception
{
    public GastosAiIndisponivelException(string mensagem, Exception? interna = null)
        : base(mensagem, interna) { }
}

/// <summary>O usuário passou do limite diário de respostas da IA (o gastos-ai respondeu 429).</summary>
public class GastosAiLimiteException : Exception
{
    public GastosAiLimiteException(string mensagem) : base(mensagem) { }
}

/// <summary>
/// Único ponto do back que fala com o gastos-ai (o serviço de IA em Python).
/// Manda a chave interna em toda chamada e o id do usuário logado (que o controller tira do JWT).
/// Não faz retry: o gastos-ai já tenta de novo e usa o modelo reserva.
/// Repetir aqui também multiplicaria as tentativas (3 aqui x 6 lá = 18 chamadas por pergunta).
/// </summary>
public class GastosAiClient
{
    private readonly HttpClient _http;
    private readonly bool _configurado;

    public GastosAiClient(HttpClient http, IConfiguration config)
    {
        _http = http;

        var baseUrl = config["GastosAi:BaseUrl"];
        var chave = config["GastosAi:ChaveInterna"];

        // Não lança erro aqui: se a configuração faltar, só as rotas de IA falham,
        // e o resto do back (que também recebe este cliente por injeção) continua funcionando.
        _configurado = !string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(chave);
        if (!_configurado) return;

        // A barra no final faz "gerar" ser somado ao endereço base corretamente
        _http.BaseAddress = new Uri(baseUrl!.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Add("X-Chave-Interna", chave);

        // O pior caso do gastos-ai (retry + modelo reserva) fica perto de 70 s; acima disso, desistimos.
        _http.Timeout = TimeSpan.FromSeconds(
            int.TryParse(config["GastosAi:TimeoutSegundos"], out var segundos) ? segundos : 90);
    }

    /// <summary>Rota de teste: manda um texto solto, sem instrução de sistema.</summary>
    public Task<RespostaIa> TesteLlmAsync(int usuarioId, string texto, CancellationToken ct = default) =>
        EnviarAsync("teste-llm", usuarioId, new { texto }, ct);

    /// <summary>
    /// Rota geral: o prompt já vem montado com os dados do usuário.
    /// "funcionalidade" identifica quem pediu (ex.: "chat") no registro de custo do gastos-ai.
    /// </summary>
    public Task<RespostaIa> GerarAsync(
        int usuarioId,
        string funcionalidade,
        string prompt,
        string? instrucaoSistema = null,
        double? temperatura = null,
        CancellationToken ct = default) =>
        EnviarAsync("gerar", usuarioId, new
        {
            prompt,
            funcionalidade,
            instrucao_sistema = instrucaoSistema,
            temperatura,
        }, ct);

    private async Task<RespostaIa> EnviarAsync(string rota, int usuarioId, object corpo, CancellationToken ct)
    {
        if (!_configurado)
            throw new GastosAiIndisponivelException("gastos-ai não configurado (GastosAi:BaseUrl / GastosAi:ChaveInterna).");

        using var requisicao = new HttpRequestMessage(HttpMethod.Post, rota)
        {
            Content = JsonContent.Create(corpo)
        };
        requisicao.Headers.Add("X-Usuario-Id", usuarioId.ToString());

        HttpResponseMessage resposta;
        try
        {
            resposta = await _http.SendAsync(requisicao, ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // Estourou o timeout do HttpClient (não foi o usuário que cancelou)
            throw new GastosAiIndisponivelException("O gastos-ai não respondeu a tempo.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new GastosAiIndisponivelException("Não foi possível conectar ao gastos-ai.", ex);
        }

        using (resposta)
        {
            if (resposta.StatusCode == HttpStatusCode.TooManyRequests)
                throw new GastosAiLimiteException(
                    "Você atingiu o limite diário de perguntas à IA. Ele é renovado em até 24 horas.");

            if (resposta.StatusCode == HttpStatusCode.ServiceUnavailable)
                throw new GastosAiIndisponivelException("A IA está indisponível no momento.");

            if (!resposta.IsSuccessStatusCode)
            {
                var detalhe = await resposta.Content.ReadAsStringAsync(ct);
                throw new GastosAiIndisponivelException(
                    $"gastos-ai respondeu {(int)resposta.StatusCode}: {detalhe}");
            }

            return await resposta.Content.ReadFromJsonAsync<RespostaIa>(ct)
                ?? throw new GastosAiIndisponivelException("O gastos-ai devolveu uma resposta vazia.");
        }
    }
}
