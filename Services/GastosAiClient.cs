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

/// <summary>O gastos-ai disse que a IA está indisponível (503) ou não respondeu a tempo.</summary>
public class GastosAiIndisponivelException : Exception
{
    public GastosAiIndisponivelException(string mensagem, Exception? interna = null)
        : base(mensagem, interna) { }
}

/// <summary>
/// Único ponto do back que fala com o gastos-ai.
/// Manda a chave interna em toda chamada e o id do usuário logado (que o controller tira do JWT).
/// Não faz retry: o gastos-ai já tenta de novo e usa o modelo reserva.
/// Repetir aqui também multiplicaria as tentativas (3 aqui x 6 lá = 18 chamadas por pergunta).
/// </summary>
public class GastosAiClient
{
    private readonly HttpClient _http;

    public GastosAiClient(HttpClient http, IConfiguration config)
    {
        _http = http;

        var baseUrl = config["GastosAi:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("GastosAi:BaseUrl não configurado.");
        // A barra no final faz "teste-llm" ser somado ao endereço base corretamente
        _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");

        var chave = config["GastosAi:ChaveInterna"];
        if (string.IsNullOrWhiteSpace(chave))
            throw new InvalidOperationException("GastosAi:ChaveInterna não configurada.");
        _http.DefaultRequestHeaders.Add("X-Chave-Interna", chave);

        // O pior caso do gastos-ai (retry + modelo reserva) fica perto de 70 s; acima disso, desistimos.
        _http.Timeout = TimeSpan.FromSeconds(
            int.TryParse(config["GastosAi:TimeoutSegundos"], out var segundos) ? segundos : 90);
    }

    public async Task<RespostaIa> TesteLlmAsync(int usuarioId, string texto, CancellationToken ct = default)
    {
        using var requisicao = new HttpRequestMessage(HttpMethod.Post, "teste-llm")
        {
            Content = JsonContent.Create(new { texto })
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
            if (resposta.StatusCode == HttpStatusCode.ServiceUnavailable)
                throw new GastosAiIndisponivelException("A IA está indisponível no momento.");

            resposta.EnsureSuccessStatusCode();

            return await resposta.Content.ReadFromJsonAsync<RespostaIa>(ct)
                ?? throw new InvalidOperationException("O gastos-ai devolveu uma resposta vazia.");
        }
    }
}
