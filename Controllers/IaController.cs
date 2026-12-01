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

    /// <summary>Rota de teste da integração com o gastos-ai.</summary>
    [HttpPost("teste")]
    public async Task<IActionResult> Teste(TesteIaDto dto, CancellationToken ct)
    {
        try
        {
            var resposta = await _gastosAi.TesteLlmAsync(GetUserId(), dto.Texto, ct);
            return Ok(resposta);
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
