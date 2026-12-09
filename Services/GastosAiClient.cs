using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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

/// <summary>Se o usuário aceitou a versão atual do termo de uso da IA.</summary>
public record EstadoConsentimentoIa(
    [property: JsonPropertyName("aceito")] bool Aceito,
    [property: JsonPropertyName("versao_atual")] string VersaoAtual,
    [property: JsonPropertyName("versao_aceita")] string? VersaoAceita,
    [property: JsonPropertyName("aceito_em")] DateTimeOffset? AceitoEm);

/// <summary>Sugestão de categoria para uma descrição. Categoria null = a IA não achou uma adequada.</summary>
public record SugestaoCategoriaIa(
    [property: JsonPropertyName("descricao")] string Descricao,
    [property: JsonPropertyName("categoria")] string? Categoria,
    [property: JsonPropertyName("confianca")] double Confianca);

/// <summary>Resposta da rota /categorizar do gastos-ai.</summary>
public record RespostaCategorizacaoIa(
    [property: JsonPropertyName("itens")] List<SugestaoCategoriaIa> Itens,
    [property: JsonPropertyName("modelo")] string Modelo,
    [property: JsonPropertyName("usou_reserva")] bool UsouReserva);

/// <summary>Um gasto antigo do usuário, já categorizado: vira exemplo no prompt (few-shot).</summary>
public record ExemploCategoriaIa(
    [property: JsonPropertyName("descricao")] string Descricao,
    [property: JsonPropertyName("categoria")] string Categoria);

/// <summary>O que foi sugerido e o que o usuário escolheu ao importar (vira dado de avaliação).</summary>
public record FeedbackCategorizacaoIa(
    [property: JsonPropertyName("descricao")] string Descricao,
    [property: JsonPropertyName("sugerida")] string? Sugerida,
    [property: JsonPropertyName("escolhida")] string Escolhida,
    [property: JsonPropertyName("confianca")] double? Confianca,
    [property: JsonPropertyName("origem")] string Origem);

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

/// <summary>O usuário ainda não aceitou (ou aceitou uma versão antiga do) termo de uso da IA.</summary>
public class GastosAiConsentimentoException : Exception
{
    public GastosAiConsentimentoException(string mensagem) : base(mensagem) { }
}

/// <summary>O usuário tentou aceitar uma versão do termo que não é mais a atual (409).</summary>
public class GastosAiTermoDesatualizadoException : Exception
{
    public GastosAiTermoDesatualizadoException(string mensagem) : base(mensagem) { }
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
    public async Task<RespostaIa> TesteLlmAsync(int usuarioId, string texto, CancellationToken ct = default)
    {
        using var resposta = await EnviarAsync(HttpMethod.Post, "teste-llm", usuarioId, new { texto }, ct);
        return await LerRespostaIaAsync(resposta, ct);
    }

    /// <summary>
    /// Rota geral: o prompt já vem montado com os dados do usuário.
    /// "funcionalidade" identifica quem pediu (ex.: "chat") no registro de custo do gastos-ai.
    /// </summary>
    public async Task<RespostaIa> GerarAsync(
        int usuarioId,
        string funcionalidade,
        string prompt,
        string? instrucaoSistema = null,
        double? temperatura = null,
        CancellationToken ct = default)
    {
        using var resposta = await EnviarAsync(HttpMethod.Post, "gerar", usuarioId, new
        {
            prompt,
            funcionalidade,
            instrucao_sistema = instrucaoSistema,
            temperatura,
        }, ct);
        return await LerRespostaIaAsync(resposta, ct);
    }

    /// <summary>
    /// Sugere categorias para um lote de descrições (até 50), escolhendo só entre as
    /// categorias do usuário. Os exemplos (few-shot) ajudam a IA a seguir o padrão dele.
    /// </summary>
    public async Task<RespostaCategorizacaoIa> CategorizarAsync(
        int usuarioId,
        IReadOnlyList<string> descricoes,
        IReadOnlyList<string> categorias,
        IReadOnlyList<ExemploCategoriaIa> exemplos,
        CancellationToken ct = default)
    {
        using var resposta = await EnviarAsync(HttpMethod.Post, "categorizar", usuarioId, new
        {
            descricoes,
            categorias,
            exemplos,
        }, ct);
        return await resposta.Content.ReadFromJsonAsync<RespostaCategorizacaoIa>(ct)
            ?? throw new GastosAiIndisponivelException("O gastos-ai devolveu uma resposta vazia.");
    }

    /// <summary>Envia o que foi sugerido x o que o usuário escolheu na importação.</summary>
    public async Task EnviarFeedbackCategorizacaoAsync(
        int usuarioId, IReadOnlyList<FeedbackCategorizacaoIa> itens, CancellationToken ct = default)
    {
        using var _ = await EnviarAsync(HttpMethod.Post, "categorizar/feedback", usuarioId, new { itens }, ct);
    }

    /// <summary>Se o usuário já aceitou a versão atual do termo de uso da IA.</summary>
    public async Task<EstadoConsentimentoIa> ObterConsentimentoAsync(int usuarioId, CancellationToken ct = default)
    {
        using var resposta = await EnviarAsync(HttpMethod.Get, "consentimento", usuarioId, null, ct);
        return await resposta.Content.ReadFromJsonAsync<EstadoConsentimentoIa>(ct)
            ?? throw new GastosAiIndisponivelException("O gastos-ai devolveu uma resposta vazia.");
    }

    /// <summary>Registra o aceite do termo. A versão confirma que o usuário viu o texto atual.</summary>
    public async Task AceitarConsentimentoAsync(int usuarioId, string versao, CancellationToken ct = default)
    {
        using var _ = await EnviarAsync(HttpMethod.Post, "consentimento", usuarioId, new { versao }, ct);
    }

    /// <summary>Desliga a IA para o usuário.</summary>
    public async Task RevogarConsentimentoAsync(int usuarioId, CancellationToken ct = default)
    {
        using var _ = await EnviarAsync(HttpMethod.Delete, "consentimento", usuarioId, null, ct);
    }

    private static async Task<RespostaIa> LerRespostaIaAsync(HttpResponseMessage resposta, CancellationToken ct) =>
        await resposta.Content.ReadFromJsonAsync<RespostaIa>(ct)
            ?? throw new GastosAiIndisponivelException("O gastos-ai devolveu uma resposta vazia.");

    /// <summary>
    /// Faz a chamada e transforma os erros do gastos-ai em exceções próprias.
    /// Só devolve a resposta quando ela é de sucesso (2xx). Quem chama deve descartá-la (using).
    /// </summary>
    private async Task<HttpResponseMessage> EnviarAsync(
        HttpMethod metodo, string rota, int usuarioId, object? corpo, CancellationToken ct)
    {
        if (!_configurado)
            throw new GastosAiIndisponivelException("gastos-ai não configurado (GastosAi:BaseUrl / GastosAi:ChaveInterna).");

        using var requisicao = new HttpRequestMessage(metodo, rota);
        if (corpo != null)
            requisicao.Content = JsonContent.Create(corpo);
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

        if (resposta.IsSuccessStatusCode)
            return resposta;

        using (resposta)
        {
            var detalhe = await resposta.Content.ReadAsStringAsync(ct);

            switch (resposta.StatusCode)
            {
                case HttpStatusCode.TooManyRequests:
                    throw new GastosAiLimiteException(
                        "Você atingiu o limite diário de perguntas à IA. Ele é renovado em até 24 horas.");

                case HttpStatusCode.Forbidden when CodigoDoErro(detalhe) == "consentimento_necessario":
                    throw new GastosAiConsentimentoException(
                        "Para usar os recursos de IA, aceite o termo de uso da IA.");

                case HttpStatusCode.Conflict:
                    throw new GastosAiTermoDesatualizadoException(
                        "O termo de uso da IA foi atualizado. Leia a versão nova e aceite de novo.");

                case HttpStatusCode.ServiceUnavailable:
                    throw new GastosAiIndisponivelException("A IA está indisponível no momento.");

                default:
                    throw new GastosAiIndisponivelException(
                        $"gastos-ai respondeu {(int)resposta.StatusCode}: {detalhe}");
            }
        }
    }

    /// <summary>Lê o campo "codigo" do JSON de erro do gastos-ai, se existir.</summary>
    private static string? CodigoDoErro(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("codigo", out var codigo) ? codigo.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
