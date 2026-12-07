using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Core;
using Unity.Services.Leaderboards.Model;

namespace Tienda;

/// <summary>
/// Rankings en tiempo real (Laboratorio 11). El servidor publica el TOTAL de trofeos en la tabla
/// <c>trofeos_dvsc</c> y expone la vista de temporada (cierre + tier + premio). El cliente sólo
/// lee; nunca calcula trofeos ni públicas puntajes que el servidor no haya validado.
/// </summary>
public static class Ranking
{
    public const string TablaTrofeos = "trofeos_dvsc";

    private const string UrlBaseLeaderboards = "https://leaderboards.services.api.unity.com/v1";

    private static readonly HttpClient Http = new();

    /// <summary>
    /// Publica el total de trofeos del jugador en la tabla. Devuelve el puesto (1-based) tras la
    /// actualización, o <c>0</c> si la publicación falla: un fallo del ranking NUNCA debe abortar
    /// el combate ya resuelto ni revertir sus recompensas.
    /// </summary>
    public static async Task<int> PublicarTrofeosAsync(
        IExecutionContext context, IGameApiClient api, string playerId, int trofeosTotales)
    {
        try
        {
            var respuesta = await api.Leaderboards.AddLeaderboardPlayerScoreAsync(
                context,
                context.ServiceToken,
                Guid.Parse(context.ProjectId),
                TablaTrofeos,
                playerId,
                new AddLeaderboardScore(trofeosTotales, null!, null!),
                CancellationToken.None);
            return respuesta.Data.Rank + 1;
        }
        catch (Exception)
        {
            // El ranking es best-effort: se registra como "sin puesto" (0) sin propagar.
            return 0;
        }
    }

    /// <summary>
    /// Obtiene el <c>nextReset</c> de la tabla consultando el endpoint REST de versiones con
    /// <see cref="HttpClient"/>. Se evita <c>GetLeaderboardVersionsAsync</c> del SDK porque falla al
    /// deserializar cuando aún no hay versiones archivadas. Si no se puede leer el cierre, devuelve
    /// <see cref="DateTime.MaxValue"/> (sin fecha) para no romper la vista.
    /// </summary>
    public static async Task<DateTime> LeerNextResetAsync(IExecutionContext context)
    {
        try
        {
            var url = $"{UrlBaseLeaderboards}/projects/{context.ProjectId}/leaderboards/{TablaTrofeos}/versions";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {context.ServiceToken}");
            using var response = await Http.SendAsync(request, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
                return DateTime.MaxValue;

            var json = await response.Content.ReadAsStringAsync();
            var token = JObject.Parse(json);
            var nextReset = (string?)token["nextReset"];
            if (string.IsNullOrWhiteSpace(nextReset))
                return DateTime.MaxValue;

            return DateTime.Parse(nextReset, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        }
        catch (Exception)
        {
            return DateTime.MaxValue;
        }
    }
}

/// <summary>Endpoint autoritativo de la vista de temporada (cierre, tier, premio y tiempo restante).</summary>
public sealed partial class Combate
{
    [CloudCodeFunction("VistaTemporada")]
    public async Task<object> VistaTemporada(IExecutionContext context, IGameApiClient api)
    {
        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return Result(false, "sesion_requerida");

        var segundosRestantes = 0L;
        var nextReset = await Ranking.LeerNextResetAsync(context);
        var ahoraServidor = DateTime.UtcNow;
        if (nextReset != DateTime.MaxValue)
        {
            var restante = nextReset - ahoraServidor;
            if (restante > TimeSpan.Zero)
                segundosRestantes = (long)restante.TotalSeconds;
        }

        // Puesto, puntaje y tier del propio jugador en la tabla.
        int puesto = 0;
        double trofeos = 0;
        string? tier = null;
        try
        {
            var respuesta = await api.Leaderboards.GetLeaderboardPlayerScoreAsync(
                context,
                context.ServiceToken,
                Guid.Parse(context.ProjectId),
                Ranking.TablaTrofeos,
                playerId,
                null,
                CancellationToken.None);
            puesto = respuesta.Data.Rank + 1;
            trofeos = respuesta.Data.Score;
            tier = respuesta.Data.Tier;
        }
        catch (Exception)
        {
            // Sin clasificar: se devuelve con puesto 0 (HTTP 404 / jugador sin puntaje).
            puesto = 0;
        }

        var premio = await PremioPorTierAsync(api, context, tier);

        return new
        {
            success = true,
            code = "vista_temporada",
            nombre = await NombreTemporadaAsync(api, context),
            tabla = Ranking.TablaTrofeos,
            puesto,
            trofeos,
            tier,
            premio,
            cierreUtc = nextReset == DateTime.MaxValue
                ? null
                : nextReset.ToString("O", CultureInfo.InvariantCulture),
            segundosRestantes,
            horaServidorUtc = ahoraServidor.ToString("O", CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// Cruza el tier del jugador con la llave <c>temporada</c> de Remote Config para obtener el
    /// premio textual de su rango. Devuelve null si no hay tier o no está configurado.
    /// </summary>
    private async Task<string?> PremioPorTierAsync(IGameApiClient api, IExecutionContext context, string? tier)
    {
        var temporada = await LeerTemporadaAsync(api, context);
        if (temporada == null || string.IsNullOrWhiteSpace(tier))
            return null;
        var premios = temporada["premios"] as JObject;
        return (string?)premios?[tier];
    }

    private async Task<string?> NombreTemporadaAsync(IGameApiClient api, IExecutionContext context)
    {
        var temporada = await LeerTemporadaAsync(api, context);
        return (string?)temporada?["nombre"];
    }

    private async Task<JObject?> LeerTemporadaAsync(IGameApiClient api, IExecutionContext context)
    {
        var response = await api.RemoteConfigSettings.AssignSettingsGetAsync(
            context, context.AccessToken, context.ProjectId, context.EnvironmentId,
            null!, new List<string> { "temporada" });
        var token = response.Data?.Configs?.Settings?["temporada"];
        if (token == null)
            return null;
        try
        {
            var json = TokenToJson(token);
            return json == null ? null : JObject.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
