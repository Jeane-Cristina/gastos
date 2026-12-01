using System.ComponentModel.DataAnnotations;

namespace GastosApi.Dtos;

/// <summary>Aceite do termo de uso da IA. A versão confirma que o usuário viu o texto atual.</summary>
public class AceiteTermoIaDto
{
    [Required]
    [MaxLength(40)]
    public string Versao { get; set; } = string.Empty;
}
