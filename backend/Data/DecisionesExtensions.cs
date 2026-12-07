using Microsoft.EntityFrameworkCore;

namespace DecisionSupportAPI.Data;

/// <summary>Consultas auxiliares sobre las decisiones de despliegue registradas.</summary>
public static class DecisionesExtensions
{
    /// <summary>Ids de las versiones que tienen al menos una decisión de despliegue registrada.</summary>
    public static IQueryable<int> VersionIdsConDecision(this ApplicationDbContext ctx) =>
        from d in ctx.DecisionesDespliegue
        join r in ctx.Recomendaciones on d.RecomendacionId equals (int?)r.Id
        join e in ctx.Evaluaciones on r.EvaluacionId equals e.Id
        join res in ctx.ResultadosPrueba on e.ResultadoId equals res.Id
        select res.VersionId;
}
