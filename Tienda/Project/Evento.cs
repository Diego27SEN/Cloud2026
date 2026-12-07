using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Core;
using Unity.Services.CloudCode.Shared;
using Unity.Services.CloudSave.Model;
using Unity.Services.RemoteConfig.Model;

namespace Tienda;

/// <summary>
/// Estado de una campaña/evento de LiveOps. Todo lo relevante para el valor del juego
/// (multiplicador de daño, descuento, héroes especiales, botín exclusivo) llega desde Remote
/// Config y lo decide el servidor. El cliente sólo muestra lo que el servidor devuelve.
/// </summary>
public sealed class CampanaEvento
{
    [JsonProperty("activo")] public bool Activo { get; set; }
    [JsonProperty("id")] public string Id { get; set; } = string.Empty;
    [JsonProperty("nombre")] public string Nombre { get; set; } = string.Empty;
    [JsonProperty("inicioUtc")] public string? InicioUtc { get; set; }
    [JsonProperty("finUtc")] public string? FinUtc { get; set; }
    [JsonProperty("multiplicadorDano")] public double MultiplicadorDano { get; set; }
    [JsonProperty("descuentoTienda")] public double DescuentoTienda { get; set; }
    [JsonProperty("heroesEspeciales")] public List<string> HeroesEspeciales { get; set; } = new();
    [JsonProperty("botinExclusivo")] public List<PremioBotin> BotinExclusivo { get; set; } = new();

    /// <summary>
    /// Factor autoritativo de daño del evento. Sólo si la campaña está activa y declara un
    /// multiplicador positivo; en cualquier otro caso el daño es el normal (x1.0).
    /// </summary>
    public double FactorDano =>
        Activo && MultiplicadorDano > 0 ? MultiplicadorDano : 1.0;

    /// <summary>
    /// Precio final de compra. El descuento SÓLO aplica a los ítems declarados en
    /// <see cref="HeroesEspeciales"/> y cuando hay campaña activa con descuento positivo.
    /// El cálculo vive aquí (no en el cliente) para que el precio mostrado coincida con el cobrado.
    /// </summary>
    public long PrecioConDescuento(string item, long precioBase)
    {
        if (!Activo || DescuentoTienda <= 0 ||
            !HeroesEspeciales.Contains(item))
            return precioBase;

        var factor = 1.0 - Math.Min(1.0, DescuentoTienda);
        return (long)Math.Round(precioBase * factor, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Tabla de botín efectiva del combate: la base con los premios exclusivos del evento
    /// sumados. Nunca muta la tabla base (devuelve una copia). Si la campaña no está activa o no
    /// hay botín exclusivo, devuelve la tabla base tal cual.
    /// </summary>
    public BotinConfig BotinConEvento(BotinConfig baseBotin)
    {
        if (!Activo || BotinExclusivo == null || BotinExclusivo.Count == 0)
            return baseBotin;

        var copia = new BotinConfig
        {
            Tiradas = baseBotin?.Tiradas ?? 0,
            Premios = new List<PremioBotin>()
        };
        if (baseBotin?.Premios != null)
            foreach (var premioBase in baseBotin.Premios)
                copia.Premios.Add(new PremioBotin
                {
                    Id = premioBase.Id,
                    Tipo = premioBase.Tipo,
                    Cantidad = premioBase.Cantidad,
                    Peso = premioBase.Peso
                });

        foreach (var premioEvento in BotinExclusivo)
            copia.Premios.Add(new PremioBotin
            {
                Id = premioEvento.Id,
                Tipo = premioEvento.Tipo,
                Cantidad = premioEvento.Cantidad,
                Peso = premioEvento.Peso
            });

        return copia;
    }
}

/// <summary>Bonus de bienvenida para jugadores nuevos (segmento de Remote Config).</summary>
public sealed class BonusBienvenida
{
    [JsonProperty("moneda")] public string Moneda { get; set; } = "ORO";
    [JsonProperty("cantidad")] public int Cantidad { get; set; }
}

/// <summary>
/// Reglas puras y lectura autoritativa de campañas de LiveOps (Lab 12). Describe y valida la
/// campaña pero no otorga valor: los endpoints <c>VistaEvento</c> y <c>ReclamarBonusBienvenida</c>
/// son los que acreditan saldo, siempre contra el estado Protected del servidor.
/// </summary>
public static class CampanasEvento
{
    /// <summary>Un jugador es "nuevo" (segmento de bienvenida) con nivel de cuenta &lt;= 1.</summary>
    public static bool EsNuevo(int nivelCuenta) => nivelCuenta <= 1;

    public static bool IntentarParsearUtc(string? texto, out DateTimeOffset valor)
    {
        valor = default;
        if (string.IsNullOrWhiteSpace(texto)) return false;
        return DateTimeOffset.TryParse(texto, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out valor);
    }

    /// <summary>
    /// Ventana autoritativa del evento: si la campaña está activa pero declara inicio/fin y el
    /// reloj del servidor está fuera de esa ventana, se fuerza <c>Activo = false</c>. Se valida en
    /// el servidor (no en el dispositivo) para que adelantar el reloj no encienda el evento.
    /// </summary>
    public static CampanaEvento AplicarVentana(CampanaEvento campana, DateTimeOffset ahoraUtc)
    {
        if (!campana.Activo) return campana;

        if (IntentarParsearUtc(campana.InicioUtc, out var inicio) && ahoraUtc < inicio)
            campana.Activo = false;
        else if (IntentarParsearUtc(campana.FinUtc, out var fin) && ahoraUtc >= fin)
            campana.Activo = false;

        return campana;
    }

    /// <summary>
    /// Consulta Remote Config con el segmento del jugador (atributo <c>user["nuevo"]</c>) y
    /// devuelve (campaña, bonus). Si no hay config o falla el parseo, devuelve valores apagados.
    /// </summary>
    public static async Task<(CampanaEvento campana, BonusBienvenida bonus)> LeerAsync(
        IGameApiClient api, IExecutionContext context, string playerId, bool esNuevo)
    {
        // AssignSettingsAsync (POST) responde 400 en este entorno; la variante GET
        // (AssignSettingsGetAsync) sí entrega las llaves. El segmento "nuevo" que decide
        // el Game Override se pierde en el GET: si el bonus base viene en 0, se toma el
        // valor por defecto de bienvenida para perfiles nuevos.
        var keys = new List<string> { "campana_evento", "bonus_bienvenida" };
        var types = new List<string> { "json", "json" };

        try
        {
            var response = await api.RemoteConfigSettings.AssignSettingsGetAsync(
                context, context.AccessToken, context.ProjectId, context.EnvironmentId,
                "settings", keys, types, default);
            var settings = response.Data?.Configs?.Settings;
            var campana = ParseCampana(settings != null && settings.TryGetValue("campana_evento", out var c) ? c : null);
            var bonus = ParseBonus(settings != null && settings.TryGetValue("bonus_bienvenida", out var b) ? b : null);
            return (AplicarVentana(campana, DateTimeOffset.UtcNow), bonus);
        }
        catch (Exception)
        {
            return (new CampanaEvento { Activo = false }, new BonusBienvenida());
        }
    }

    private static CampanaEvento ParseCampana(object? token)
    {
        var json = TokenToJson(token);
        if (json == null) return new CampanaEvento();
        try
        {
            return JsonConvert.DeserializeObject<CampanaEvento>(json) ?? new CampanaEvento();
        }
        catch (JsonException)
        {
            return new CampanaEvento();
        }
    }

    private static BonusBienvenida ParseBonus(object? token)
    {
        var json = TokenToJson(token);
        if (json == null) return new BonusBienvenida();
        try
        {
            return JsonConvert.DeserializeObject<BonusBienvenida>(json) ?? new BonusBienvenida();
        }
        catch (JsonException)
        {
            return new BonusBienvenida();
        }
    }
    private static string? TokenToJson(object? token)
    {
        if (token == null) return null;
        if (token is JToken jt) return jt.ToString(Formatting.None);
        if (token is string s) return s;
        return JsonConvert.SerializeObject(token);
    }
}

/// <summary>
/// Endpoints autoritativos de LiveOps (Lab 12): vista del evento y reclamación del bonus de
/// bienvenida. Ambos leen el estado Protected real del servidor; el cliente sólo pide y muestra.
/// </summary>
public sealed partial class Combate
{
    private const string CampanaEventoKey = "campana_evento";
    private const string BonusBienvenidaKey = "bonus_bienvenida";
    private const string BonoBienvenidaFlag = "bono_bienvenida";

    [CloudCodeFunction("DebugConfig")]
    public async Task<object> DebugConfig(IExecutionContext context, IGameApiClient api)
    {
        var intentos = new List<object>();

        try
        {
            var get = await api.RemoteConfigSettings.AssignSettingsGetAsync(
                context, context.AccessToken, context.ProjectId, context.EnvironmentId,
                "settings", null, null, default);
            var settings = get.Data?.Configs?.Settings;
            var dump = new JObject();
            if (settings != null)
                foreach (var kv in settings)
                    dump[kv.Key] = JToken.FromObject(kv.Value ?? new JObject());
            intentos.Add(new
            {
                nombre = "GET_null",
                success = true,
                llaves = settings == null ? new List<string>() : new List<string>(settings.Keys),
                campanaCruda = dump["campana_evento"]?.ToString(Formatting.None) ?? "(null)",
                bonusCrudo = dump["bonus_bienvenida"]?.ToString(Formatting.None) ?? "(null)"
            });
        }
        catch (Exception ex)
        {
            intentos.Add(new { nombre = "GET_null", success = false, error = ex.GetType().Name + ": " + ex.Message });
        }

        try
        {
            var keys = new List<string> { "campana_evento", "bonus_bienvenida" };
            var types = new List<string> { "json", "json" };
            var get = await api.RemoteConfigSettings.AssignSettingsGetAsync(
                context, context.AccessToken, context.ProjectId, context.EnvironmentId,
                "settings", keys, types, default);
            var settings = get.Data?.Configs?.Settings;
            var dump = new JObject();
            if (settings != null)
                foreach (var kv in settings)
                    dump[kv.Key] = JToken.FromObject(kv.Value ?? new JObject());
            intentos.Add(new
            {
                nombre = "GET_json",
                success = true,
                llaves = settings == null ? new List<string>() : new List<string>(settings.Keys),
                campanaCruda = dump["campana_evento"]?.ToString(Formatting.None) ?? "(null)",
                bonusCrudo = dump["bonus_bienvenida"]?.ToString(Formatting.None) ?? "(null)"
            });
        }
        catch (Exception ex)
        {
            intentos.Add(new { nombre = "GET_json", success = false, error = ex.GetType().Name + ": " + ex.Message });
        }

        return new { success = true, intentos };
    }


    [CloudCodeFunction("VistaEvento")]
    public async Task<object> VistaEvento(IExecutionContext context, IGameApiClient api)
    {
        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return Result(false, "sesion_requerida");

        var items = await LeerProtectedAsync(api, context, playerId,
            new List<string> { PerfilKey, SaldosKey });
        var map = items.ToDictionary(x => x.Key, StringComparer.Ordinal);

        var perfil = ToJObject(ToObject(map, PerfilKey)) ?? new JObject { ["version"] = 1, ["nivel"] = 1 };
        var nivelCuenta = (int?)(perfil["nivel"] ?? 1) ?? 1;
        var esNuevo = CampanasEvento.EsNuevo(nivelCuenta);
        var yaReclamado = (bool?)(perfil[BonoBienvenidaFlag] ?? false) ?? false;

        var (campana, bonus) = await CampanasEvento.LeerAsync(api, context, playerId, esNuevo);

        var ahora = DateTimeOffset.UtcNow;
        long segundosRestantes = 0;
        if (campana.Activo && CampanasEvento.IntentarParsearUtc(campana.FinUtc, out var fin))
            segundosRestantes = Math.Max(0, (long)Math.Ceiling((fin - ahora).TotalSeconds));

        // El bonus de bienvenida SÓLO se ofrece al segmento "nuevo" y una sola vez.
        var bonusCantidad = esNuevo && !yaReclamado ? bonus.Cantidad : 0;

        return new
        {
            success = true,
            code = "vista_evento",
            esNuevo,
            nivelCuenta,
            horaServidorUtc = ahora.ToString("O", CultureInfo.InvariantCulture),
            activo = campana.Activo,
            id = campana.Id,
            nombre = campana.Nombre,
            inicioUtc = campana.InicioUtc,
            finUtc = campana.FinUtc,
            multiplicadorDano = campana.FactorDano,
            descuentoTienda = campana.DescuentoTienda,
            heroesEspeciales = campana.HeroesEspeciales,
            segundosRestantes,
            bonusBienvenida = new
            {
                disponible = esNuevo && !yaReclamado,
                moneda = bonus.Moneda,
                cantidad = bonusCantidad
            }
        };
    }

    [CloudCodeFunction("ReclamarBonusBienvenida")]
    public async Task<object> ReclamarBonusBienvenida(IExecutionContext context, IGameApiClient api)
    {
        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return Result(false, "sesion_requerida");

        var items = await LeerProtectedAsync(api, context, playerId,
            new List<string> { PerfilKey, SaldosKey });
        var map = items.ToDictionary(x => x.Key, StringComparer.Ordinal);

        var perfil = ToJObject(ToObject(map, PerfilKey)) ?? new JObject { ["version"] = 1, ["nivel"] = 1 };
        var saldos = NormalizeBalances(ToObject(map, SaldosKey));

        var nivelCuenta = (int?)(perfil["nivel"] ?? 1) ?? 1;
        if (!CampanasEvento.EsNuevo(nivelCuenta))
            return Result(false, "jugador_no_nuevo");

        if ((bool?)(perfil[BonoBienvenidaFlag] ?? false) == true)
            return Result(false, "bonus_ya_reclamado");

        var (_, bonus) = await CampanasEvento.LeerAsync(api, context, playerId, esNuevo: true);
        if (string.IsNullOrWhiteSpace(bonus.Moneda) || bonus.Cantidad <= 0)
            return Result(false, "bonus_no_disponible");

        AddBalance(saldos, bonus.Moneda, bonus.Cantidad);
        perfil[BonoBienvenidaFlag] = true;
        perfil["version"] = 1;

        var batch = new List<SetItemBody>();
        if (map.TryGetValue(SaldosKey, out var saldosItem))
            batch.Add(new SetItemBody(SaldosKey, saldos, saldosItem.WriteLock!));
        if (map.TryGetValue(PerfilKey, out var perfilItem))
            batch.Add(new SetItemBody(PerfilKey, perfil, perfilItem.WriteLock!));

        try
        {
            await api.CloudSaveData.SetProtectedItemBatchAsync(context, context.ServiceToken,
                context.ProjectId, playerId, new SetItemBatchBody(batch));
        }
        catch (ApiException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            return Result(false, "conflicto_reintentar");
        }

        return new
        {
            success = true,
            code = "bonus_reclamado",
            moneda = bonus.Moneda,
            cantidad = bonus.Cantidad,
            saldoNuevo = GetBalance(saldos, bonus.Moneda),
            saldos = saldos.DeepClone(),
            perfil = perfil.DeepClone()
        };
    }
}
