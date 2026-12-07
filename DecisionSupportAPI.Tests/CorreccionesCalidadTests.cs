using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using DecisionSupportAPI.Auth;
using DecisionSupportAPI.Controllers;
using DecisionSupportAPI.Data;
using DecisionSupportAPI.DTOs;
using DecisionSupportAPI.Models;
using DecisionSupportAPI.Services;

namespace DecisionSupportAPI.Tests;

/// <summary>
/// Pruebas de las correcciones de calidad hechas tras la revisión de punta a punta del sistema
/// (sesión de baja de usuarios, trazabilidad de decisiones, límites del plan, rangos y seguridad).
/// </summary>
public class CorreccionesCalidadTests
{
    // Servicio de suscripción cuyos límites de plan están agotados (el fake común siempre permite).
    private class PlanLlenoSuscripcionService : ISuscripcionService
    {
        public Task<Suscripcion?> GetSuscripcionActivaAsync() => Task.FromResult<Suscripcion?>(null);
        public Task<PlanSuscripcion?> GetPlanActivoAsync() => Task.FromResult<PlanSuscripcion?>(null);
        public Task<LimiteVerificacion> VerificarLimiteProyectosAsync() => Task.FromResult(new LimiteVerificacion(false, "Límite de proyectos."));
        public Task<LimiteVerificacion> VerificarLimiteUsuariosAsync() => Task.FromResult(new LimiteVerificacion(false, "Límite de usuarios."));
        public Task<LimiteVerificacion> VerificarLimiteEvaluacionesMesAsync() => Task.FromResult(new LimiteVerificacion(true));
        public Task<LimiteVerificacion> VerificarTamanoArchivoAsync(long tamanoBytes)
            => Task.FromResult(tamanoBytes > 1000 ? new LimiteVerificacion(false, "Archivo demasiado grande.") : new LimiteVerificacion(true));
        public Task<LimiteVerificacion> VerificarFeatureAsync(Func<PlanSuscripcion, bool> selector, string nombreFeature) => Task.FromResult(new LimiteVerificacion(true));
    }

    private static async Task<(int proyectoId, int versionId, int resultadoId, int recomendacionId)> SeedCadenaAsync(
        ApplicationDbContext ctx, string tipo = "no_desplegar", bool conDecision = false)
    {
        var p = new Proyecto { Nombre = "Proyecto " + Guid.NewGuid().ToString("N")[..6], Estado = "activo" };
        ctx.Proyectos.Add(p); await ctx.SaveChangesAsync();
        var v = new Models.Version { ProyectoId = p.Id, NumeroVersion = "1.0.0" };
        ctx.Versiones.Add(v); await ctx.SaveChangesAsync();
        var r = new ResultadoPrueba { VersionId = v.Id, NombreArchivo = "output.json" };
        ctx.ResultadosPrueba.Add(r); await ctx.SaveChangesAsync();
        var e = new Evaluacion { ResultadoId = r.Id, EstadoEvaluacion = "completada" };
        ctx.Evaluaciones.Add(e); await ctx.SaveChangesAsync();
        var rec = new Recomendacion { EvaluacionId = e.Id, TipoRecomendacion = tipo, Justificacion = "x" };
        ctx.Recomendaciones.Add(rec); await ctx.SaveChangesAsync();
        if (conDecision)
        {
            ctx.DecisionesDespliegue.Add(new DecisionDespliegue { RecomendacionId = rec.Id, DecisionFinal = "rechazado", Comentario = "ok" });
            await ctx.SaveChangesAsync();
        }
        return (p.Id, v.Id, r.Id, rec.Id);
    }

    // ───────────── Sesión de un usuario desactivado ─────────────

    [Fact(DisplayName = "Un usuario desactivado con el JWT vigente deja de estar autenticado")]
    public async Task Claims_UsuarioInactivo_NoAutenticado()
    {
        var ctx = TestHelpers.NewContext();
        var u = new Usuario { Nombre = "Ana", Email = "ana@test.com", PasswordHash = "x", Estado = "inactivo" };
        ctx.Usuarios.Add(u); await ctx.SaveChangesAsync();

        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, u.IdUsuario.ToString()) }, "Bearer"));
        var resultado = await new DbClaimsTransformation(ctx).TransformAsync(principal);

        Assert.False(resultado.Identity?.IsAuthenticated ?? false);
    }

    [Fact(DisplayName = "Un usuario activo conserva su sesión y recibe los permisos vigentes de la base")]
    public async Task Claims_UsuarioActivo_RecibePermisos()
    {
        var ctx = TestHelpers.NewContext();
        var u = new Usuario { Nombre = "Carlos", Email = "c@test.com", PasswordHash = "x" };
        var rol = new Rol { NombreRol = "Líder Técnico" };
        var permiso = new Permiso { NombrePermiso = "registrar_decision" };
        ctx.AddRange(u, rol, permiso); await ctx.SaveChangesAsync();
        ctx.UsuarioRoles.Add(new UsuarioRol { IdUsuario = u.IdUsuario, IdRol = rol.IdRol });
        ctx.RolPermisos.Add(new RolPermiso { IdRol = rol.IdRol, IdPermiso = permiso.IdPermiso });
        await ctx.SaveChangesAsync();

        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, u.IdUsuario.ToString()) }, "Bearer"));
        var resultado = await new DbClaimsTransformation(ctx).TransformAsync(principal);

        Assert.True(resultado.Identity?.IsAuthenticated);
        Assert.True(resultado.HasClaim("permission", "registrar_decision"));
    }

    // ───────────── Trazabilidad de las decisiones ─────────────

    [Fact(DisplayName = "Regenerar recomendaciones NO borra la de un resultado que ya tiene decisión registrada")]
    public async Task Motor_ResultadoConDecision_NoSeRegenera()
    {
        var ctx = TestHelpers.NewContext();
        var (_, versionId, _, recId) = await SeedCadenaAsync(ctx, conDecision: true);

        await new RecommendationEngine(ctx).GenerateRecommendationsAsync(versionId);

        Assert.Single(ctx.Recomendaciones);
        Assert.Equal(recId, ctx.Recomendaciones.Single().Id);
        Assert.Equal(recId, ctx.DecisionesDespliegue.Single().RecomendacionId);
    }

    [Fact(DisplayName = "Un proyecto con decisiones registradas no se puede eliminar (409) y sigue existiendo")]
    public async Task Proyecto_ConDecisiones_NoSeElimina()
    {
        var ctx = TestHelpers.NewContext();
        var (proyectoId, _, _, _) = await SeedCadenaAsync(ctx, conDecision: true);
        var admin = TestHelpers.BuildUser(1, new[] { "Administrador" }, new[] { "gestionar_proyectos" });
        var controller = new ProyectosController(ctx, TestHelpers.NewAuditoriaService(ctx, admin), new FakeSuscripcionService(), new ProyectoAccesoService(ctx));
        TestHelpers.SetUser(controller, admin);

        var resultado = await controller.Delete(proyectoId);

        Assert.IsType<ConflictObjectResult>(resultado);
        Assert.Single(ctx.Proyectos);
        Assert.Single(ctx.DecisionesDespliegue);
    }

    [Fact(DisplayName = "Un proyecto sin decisiones sí se puede eliminar")]
    public async Task Proyecto_SinDecisiones_SeElimina()
    {
        var ctx = TestHelpers.NewContext();
        var (proyectoId, _, _, _) = await SeedCadenaAsync(ctx, conDecision: false);
        var admin = TestHelpers.BuildUser(1, new[] { "Administrador" }, new[] { "gestionar_proyectos" });
        var controller = new ProyectosController(ctx, TestHelpers.NewAuditoriaService(ctx, admin), new FakeSuscripcionService(), new ProyectoAccesoService(ctx));
        TestHelpers.SetUser(controller, admin);

        var resultado = await controller.Delete(proyectoId);

        Assert.IsType<NoContentResult>(resultado);
        Assert.Empty(ctx.Proyectos);
    }

    [Fact(DisplayName = "Una versión con decisiones registradas no se puede eliminar (409)")]
    public async Task Version_ConDecisiones_NoSeElimina()
    {
        var ctx = TestHelpers.NewContext();
        var (_, versionId, _, _) = await SeedCadenaAsync(ctx, conDecision: true);
        var admin = TestHelpers.BuildUser(1, new[] { "Administrador" }, new[] { "gestionar_proyectos" });
        var controller = new VersionesController(ctx, TestHelpers.NewAuditoriaService(ctx, admin), new ProyectoAccesoService(ctx));
        TestHelpers.SetUser(controller, admin);

        var resultado = await controller.Delete(versionId);

        Assert.IsType<ConflictObjectResult>(resultado);
        Assert.Single(ctx.Versiones);
    }

    // ───────────── Límites del plan al reactivar ─────────────

    [Fact(DisplayName = "Reactivar un proyecto inactivo respeta el máximo de proyectos del plan (402)")]
    public async Task Proyecto_Reactivar_RespetaLimite()
    {
        var ctx = TestHelpers.NewContext();
        var p = new Proyecto { Nombre = "Dormido", Estado = "inactivo" };
        ctx.Proyectos.Add(p); await ctx.SaveChangesAsync();
        var admin = TestHelpers.BuildUser(1, new[] { "Administrador" }, new[] { "gestionar_proyectos" });
        var controller = new ProyectosController(ctx, TestHelpers.NewAuditoriaService(ctx, admin), new PlanLlenoSuscripcionService(), new ProyectoAccesoService(ctx));
        TestHelpers.SetUser(controller, admin);

        var resultado = await controller.Update(p.Id, new UpdateProyectoDto { Estado = "activo" });

        Assert.Equal(402, Assert.IsType<ObjectResult>(resultado).StatusCode);
        Assert.Equal("inactivo", ctx.Proyectos.Single().Estado);
    }

    private static UsuariosController NuevoUsuariosController(ApplicationDbContext ctx, ClaimsPrincipal user, ISuscripcionService? suscripcion = null)
    {
        var auth = new AuthenticationService(ctx, new ConfigurationBuilder().Build());
        var controller = new UsuariosController(ctx, auth, TestHelpers.NewAuditoriaService(ctx, user), suscripcion ?? new FakeSuscripcionService());
        TestHelpers.SetUser(controller, user);
        return controller;
    }

    private static async Task<(int adminId, int analistaId)> SeedAdminYAnalistaAsync(ApplicationDbContext ctx, int cantidadAdmins = 1)
    {
        var rolAdmin = new Rol { NombreRol = "Administrador" };
        var rolAnalista = new Rol { NombreRol = "Analista QA" };
        ctx.AddRange(rolAdmin, rolAnalista); await ctx.SaveChangesAsync();
        int primerAdmin = 0;
        for (var i = 0; i < cantidadAdmins; i++)
        {
            var a = new Usuario { Nombre = "Admin " + i, Email = $"admin{i}@test.com", PasswordHash = "x" };
            ctx.Usuarios.Add(a); await ctx.SaveChangesAsync();
            ctx.UsuarioRoles.Add(new UsuarioRol { IdUsuario = a.IdUsuario, IdRol = rolAdmin.IdRol });
            if (i == 0) primerAdmin = a.IdUsuario;
        }
        var an = new Usuario { Nombre = "Ana", Email = "ana@test.com", PasswordHash = "x", Estado = "inactivo" };
        ctx.Usuarios.Add(an); await ctx.SaveChangesAsync();
        ctx.UsuarioRoles.Add(new UsuarioRol { IdUsuario = an.IdUsuario, IdRol = rolAnalista.IdRol });
        await ctx.SaveChangesAsync();
        return (primerAdmin, an.IdUsuario);
    }

    [Fact(DisplayName = "Reactivar un usuario inactivo respeta el máximo de usuarios del plan (402)")]
    public async Task Usuario_Reactivar_RespetaLimite()
    {
        var ctx = TestHelpers.NewContext();
        var (adminId, analistaId) = await SeedAdminYAnalistaAsync(ctx);
        var controller = NuevoUsuariosController(ctx, TestHelpers.BuildUser(adminId, new[] { "Administrador" }, new[] { "gestionar_usuarios" }), new PlanLlenoSuscripcionService());

        var resultado = await controller.ToggleEstado(analistaId, new EstadoRequest(true));

        Assert.Equal(402, Assert.IsType<ObjectResult>(resultado).StatusCode);
        Assert.Equal("inactivo", ctx.Usuarios.Single(u => u.IdUsuario == analistaId).Estado);
    }

    // ───────────── El sistema no puede quedarse sin administrador ─────────────

    [Fact(DisplayName = "No se puede desactivar al único administrador activo (400)")]
    public async Task Usuario_UnicoAdmin_NoSeDesactiva()
    {
        var ctx = TestHelpers.NewContext();
        var (adminId, _) = await SeedAdminYAnalistaAsync(ctx);
        var controller = NuevoUsuariosController(ctx, TestHelpers.BuildUser(adminId, new[] { "Administrador" }, new[] { "gestionar_usuarios" }));

        var resultado = await controller.ToggleEstado(adminId, new EstadoRequest(false));

        Assert.IsType<BadRequestObjectResult>(resultado);
        Assert.Equal("activo", ctx.Usuarios.Single(u => u.IdUsuario == adminId).Estado);
    }

    [Fact(DisplayName = "Con dos administradores sí se puede desactivar a uno")]
    public async Task Usuario_DosAdmins_UnoSeDesactiva()
    {
        var ctx = TestHelpers.NewContext();
        var (adminId, _) = await SeedAdminYAnalistaAsync(ctx, cantidadAdmins: 2);
        var controller = NuevoUsuariosController(ctx, TestHelpers.BuildUser(adminId, new[] { "Administrador" }, new[] { "gestionar_usuarios" }));

        var resultado = await controller.ToggleEstado(adminId, new EstadoRequest(false));

        Assert.IsType<OkObjectResult>(resultado);
        Assert.Equal("inactivo", ctx.Usuarios.Single(u => u.IdUsuario == adminId).Estado);
    }

    [Fact(DisplayName = "El único administrador no puede quitarse su propio rol (400)")]
    public async Task Usuario_UnicoAdmin_NoPierdeElRol()
    {
        var ctx = TestHelpers.NewContext();
        var (adminId, _) = await SeedAdminYAnalistaAsync(ctx);
        var controller = NuevoUsuariosController(ctx, TestHelpers.BuildUser(adminId, new[] { "Administrador" }, new[] { "gestionar_usuarios" }));

        var resultado = await controller.Update(adminId, new UpdateUsuarioRequest("Admin 0", "admin0@test.com", "Analista QA"));

        Assert.IsType<BadRequestObjectResult>(resultado);
        Assert.Contains(ctx.UsuarioRoles, ur => ur.IdUsuario == adminId && ur.Estado == "activo" && ur.Rol!.NombreRol == "Administrador");
    }

    // ───────────── Rangos y umbrales ─────────────

    [Fact(DisplayName = "Un umbral de porcentaje mayor que 100 se rechaza; el de tiempo (segundos) no tiene ese tope")]
    public async Task Regla_UmbralPorcentaje_NoPasaDe100()
    {
        var ctx = TestHelpers.NewContext();
        var exito = new ReglaEvaluacion { Nombre = "Tasa de éxito", Criterio = "tasa_exito", Umbral = 90m };
        var tiempo = new ReglaEvaluacion { Nombre = "Tiempo", Criterio = "tiempo_ejecucion", Umbral = 120m };
        ctx.ReglasEvaluacion.AddRange(exito, tiempo); await ctx.SaveChangesAsync();
        var admin = TestHelpers.BuildUser(1, new[] { "Administrador" }, new[] { "gestionar_reglas" });
        var controller = new ReglaEvaluacionController(ctx, TestHelpers.NewAuditoriaService(ctx, admin), new ProyectoAccesoService(ctx));
        TestHelpers.SetUser(controller, admin);

        Assert.IsType<BadRequestObjectResult>(await controller.UpdateUmbral(exito.Id, new UpdateUmbralRequest(150m, null)));
        Assert.IsType<OkObjectResult>(await controller.UpdateUmbral(exito.Id, new UpdateUmbralRequest(100m, null)));
        Assert.IsType<OkObjectResult>(await controller.UpdateUmbral(tiempo.Id, new UpdateUmbralRequest(300m, null)));
    }

    private static string ReporteConTiempo(string segundos) =>
        "{\"generator\":\"Robot 7.4\",\"generated\":\"2026-01-01T00:00:00\",\"suite\":{\"name\":\"S\",\"status\":\"PASS\",\"elapsed_time\":" + segundos + "},"
        + "\"statistics\":{\"total\":{\"pass\":1,\"fail\":0,\"skip\":0}}}";

    [Fact(DisplayName = "El parser rechaza un tiempo de ejecución que no cabe en la base (antes: 500)")]
    public void Parser_TiempoEnorme_Rechazado()
    {
        Assert.Throws<FormatoReporteInvalidoException>(() => RobotFrameworkParser.Parsear(ReporteConTiempo("99999999999")));
        Assert.Equal(99999999.99m, RobotFrameworkParser.Parsear(ReporteConTiempo("99999999.99")).TiempoEjecucion);
    }

    [Fact(DisplayName = "El DTO de resultado limita el tiempo de ejecución a lo que admite la columna")]
    public void Dto_TiempoEjecucion_TieneRangoValido()
    {
        var attr = typeof(CreateResultadoPruebaDto).GetProperty(nameof(CreateResultadoPruebaDto.TiempoEjecucion))!
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RangeAttribute), false)
            .Cast<System.ComponentModel.DataAnnotations.RangeAttribute>().Single();
        Assert.True(Convert.ToDouble(attr.Maximum) <= 99999999.99);
    }

    // ───────────── Tamaño de archivo medido en el servidor ─────────────

    [Fact(DisplayName = "La carga manual mide el tamaño real del contenido aunque el cliente informe uno menor (402)")]
    public async Task Ingesta_TamanoMedidoEnServidor()
    {
        var ctx = TestHelpers.NewContext();
        var (_, versionId, _, _) = await SeedCadenaAsync(ctx);
        var user = TestHelpers.BuildUser(1, new[] { "Administrador" }, new[] { "cargar_resultados" });
        var servicio = new IngestaResultadosService(ctx, new MetricsCalculationService(ctx), new RecommendationEngine(ctx),
            TestHelpers.NewAuditoriaService(ctx, user), new PlanLlenoSuscripcionService(), new FakeEmailService());

        var resultado = await servicio.IngestarAsync(new CreateResultadoPruebaDto
        {
            VersionId = versionId, NombreArchivo = "a.json", TotalPruebas = 10, PruebasExitosas = 10, PruebasFallidas = 0,
            Cobertura = 100, TiempoEjecucion = 5,
            TamanoBytes = 1,                         // el cliente miente
            ContenidoReporte = new string('x', 5000) // el contenido real pesa más que el límite del fake (1000)
        });

        Assert.Equal(402, resultado.StatusCode);
    }

    // ───────────── Seguridad ─────────────

    [Fact(DisplayName = "El webhook de AdamsPay no se acepta si no hay secreto configurado")]
    public void AdamsPay_SinSecreto_NoValidaHmac()
    {
        var servicio = new AdamsPayService(null!, new ConfigurationBuilder().Build(), NullLogger<AdamsPayService>.Instance);
        var cuerpo = "{\"notify\":{}}";
        // MD5("adams" + cuerpo + "") calculado por quien no conoce ningún secreto
        var hmacCalculable = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("adams" + cuerpo))).ToLowerInvariant();

        Assert.False(servicio.ValidateWebhookHmac(cuerpo, hmacCalculable));
    }
}
