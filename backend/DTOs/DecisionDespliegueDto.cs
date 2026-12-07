using System.ComponentModel.DataAnnotations;

namespace DecisionSupportAPI.DTOs;

public class DecisionDespliegueDto
{
    public int Id { get; set; }
    public int? RecomendacionId { get; set; }
    public int? UsuarioDecisorId { get; set; }
    public string? DecisionFinal { get; set; }
    public string? Comentario { get; set; }
    public bool EsOverride { get; set; }
    public DateTime FechaDecision { get; set; }
}

public class CreateDecisionDespliegueDto
{
    public int RecomendacionId { get; set; }
    public required string DecisionFinal { get; set; }

    [StringLength(1000, ErrorMessage = "La justificación no puede superar los 1000 caracteres.")]
    public required string Comentario { get; set; }
}
