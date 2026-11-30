using System.ComponentModel.DataAnnotations;

namespace GastosApi.Dtos;

public class TesteIaDto
{
    [Required]
    [MaxLength(2000)]
    public string Texto { get; set; } = string.Empty;
}
