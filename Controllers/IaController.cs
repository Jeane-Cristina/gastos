using GastosApi.Dtos;
using GastosApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace GastosApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class IaController : ControllerBase
{
    private readonly GastosAiClient _gastosAi;
    private readonly ILogger<IaController> _logger;

    public IaController(GastosAiClient gastosAi, ILogger<IaController> logger)
    {
        _gastosAi = gastosAi;
        _logger = logger;
    }

    // O id vem do JWT validado, nunca do corpo da requisição: o usuário não consegue se passar por outro.
    private int GetUserId() =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>Se o usuário já aceitou a versão atual do termo de uso da IA.</summary>
    [HttpGet("consentimento")]
    public async Task<IActionResult> VerConsentimento(CancellationToken ct)
    {
        try
        {
            return Ok(await _gastosAi.ObterConsentimentoAsync(GetUserId(), ct));
        }
        catch (GastosAiIndisponivelException ex)
        {
            _logger.LogWarning(ex, "gastos-ai indisponível");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Não foi possível verificar o uso da IA agora." });
        }
    }

    /// <summary>Aceite do termo de uso da IA.</summary>
    [HttpPost("consentimento")]
    public async Task<IActionResult> AceitarConsentimento(AceiteTermoIaDto dto, CancellationToken ct)
    {
        try
        {
            await _gastosAi.AceitarConsentimentoAsync(GetUserId(), dto.Versao, ct);
            return NoContent();
        }
        catch (GastosAiTermoDesatualizadoException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (GastosAiIndisponivelException ex)
        {
            _logger.LogWarning(ex, "gastos-ai indisponível");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Não foi possível registrar o aceite agora. Tente novamente." });
        }
    }

    /// <summary>Desliga a IA para o usuário.</summary>
    [HttpDelete("consentimento")]
    public async Task<IActionResult> RevogarConsentimento(CancellationToken ct)
    {
        try
        {
            await _gastosAi.RevogarConsentimentoAsync(GetUserId(), ct);
            return NoContent();
        }
        catch (GastosAiIndisponivelException ex)
        {
            _logger.LogWarning(ex, "gastos-ai indisponível");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Não foi possível desligar a IA agora. Tente novamente." });
        }
    }

    /// <summary>
    /// Ao confirmar a importação, o front manda o que foi sugerido e o que o usuário escolheu.
    /// É melhor esforço: se o gastos-ai estiver fora, a importação já foi feita e nada muda para o usuário.
    /// </summary>
    [HttpPost("categorizacao/feedback")]
    public async Task<IActionResult> FeedbackCategorizacao(CategorySuggestionFeedbackDto dto, CancellationToken ct)
    {
        var itens = dto.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.Description)
                        && !string.IsNullOrWhiteSpace(i.ChosenCategory)
                        && i.Source is CategorySuggestionService.OrigemHistorico
                            or CategorySuggestionService.OrigemIa
                            or CategorySuggestionService.OrigemHistoricoParecido)
            .Take(500)
            .Select(i => new FeedbackCategorizacaoIa(
                Truncar(i.Description, 200),
                string.IsNullOrWhiteSpace(i.SuggestedCategory) ? null : Truncar(i.SuggestedCategory, 60),
                Truncar(i.ChosenCategory, 60),
                i.Confidence is >= 0 and <= 1 ? i.Confidence : null,
                i.Source))
            .ToList();

        if (itens.Count == 0) return NoContent();

        try
        {
            await _gastosAi.EnviarFeedbackCategorizacaoAsync(GetUserId(), itens, ct);
        }
        catch (Exception ex) when (ex is GastosAiIndisponivelException or GastosAiConsentimentoException or GastosAiLimiteException)
        {
            _logger.LogWarning("Feedback da categorização não enviado: {Motivo}", ex.Message);
        }
        return NoContent();
    }

    private static string Truncar(string texto, int maximo)
    {
        var limpo = texto.Trim();
        return limpo.Length <= maximo ? limpo : limpo[..maximo];
    }

    /// <summary>Rota de teste da integração com o gastos-ai.</summary>
    [HttpPost("teste")]
    public async Task<IActionResult> Teste(TesteIaDto dto, CancellationToken ct)
    {
        try
        {
            var resposta = await _gastosAi.TesteLlmAsync(GetUserId(), dto.Texto, ct);
            return Ok(resposta);
        }
        catch (GastosAiConsentimentoException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message, code = "ai_consent_required" });
        }
        catch (GastosAiLimiteException ex)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = ex.Message });
        }
        catch (GastosAiIndisponivelException ex)
        {
            _logger.LogWarning(ex, "gastos-ai indisponível");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "A IA está indisponível no momento. Tente novamente em instantes." });
        }
    }
}
