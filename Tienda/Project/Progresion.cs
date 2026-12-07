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

namespace Tienda;

/// <summary>
/// Reglas puras de progresión (sin dependencias de la nube) + el endpoint autoritativo
/// <c>DesbloquearNodo</c>. Toda la aritmética de XP, subida de nivel, bono por nivel y tirada de
/// botín vive aquí para poder probarla con pruebas unitarias deterministas. El servidor es la
/// única autoridad: el cliente nunca calcula XP, niveles, botín ni coste de talentos.
/// </summary>
public static class ReglasProgresion
{
    /// <summary>
    /// XP que otorga un combate: base (victoria o derrota) + <c>porTurno * min(turnos, topeTurnos)</c>.
    /// El filtrado de héroes caídos (cuando <c>caidosGanan == false</c>) lo aplica quien llama,
    /// pasando 0 al héroe que no debe ganar; la cuenta siempre suma (con <paramref name="heroeVivo"/>
    /// = true). El parámetro <paramref name="heroeVivo"/> documenta esa intención pero la decisión
    /// de conceder o no XP a un caído vive en el llamador para mantener esta regla pura y simple.
    /// </summary>
    public static int ExperienciaDelCombate(
        ProgresionConfig cfg, bool victoria, int turnos, bool heroeVivo = true)
    {
        _ = heroeVivo; // el gating de caídos lo decide el llamador
        var exp = cfg.Experiencia;
        var baseXp = victoria ? exp.Victoria : exp.Derrota;
        var porTurnos = exp.PorTurno * Math.Min(turnos, exp.TopeTurnos);
        return baseXp + porTurnos;
    }

    /// <summary>
    /// Aplica XP a un nivel y devuelve (nuevoNivel, xpRestante). Sube mientras el total alcance
    /// el coste del siguiente nivel y no se haya llegado al máximo. El coste para pasar del nivel
    /// <c>n</c> al <c>n+1</c> es <c>costoBase * n * n</c>. Conserva el sobrante; si alcanza el
    /// máximo, descarta la XP extra.
    /// </summary>
    public static (int nivel, int experiencia) Aplicar(NivelesConfig niveles, int nivel, int experiencia, int ganada)
    {
        var total = experiencia + ganada;

        while (nivel < niveles.Maximo && total >= CostoParaSubir(niveles, nivel))
        {
            total -= CostoParaSubir(niveles, nivel);
            nivel++;
        }

        // Al llegar al máximo se descarta la XP sobrante (no acumula para "nivel 11").
        if (nivel >= niveles.Maximo)
            total = 0;

        return (nivel, total);
    }

    /// <summary>Coste de XP para pasar del nivel <paramref name="nivel"/> al siguiente.</summary>
    public static int CostoParaSubir(NivelesConfig niveles, int nivel) =>
        niveles.CostoBase * nivel * nivel;

    /// <summary>
    /// Cambio autoritativo de trofeos tras un combate. Si hubo <paramref name="victoria"/> se
    /// suman los trofeos del rival. Si no, se resta la mitad (redondeada hacia abajo) de los
    /// trofeos del rival, pero sin bajar de cero ni gastar más trofeos de los que se tienen:
    /// <c>-min(max(0, trofeosActuales), trofeosDelRival / 2)</c>.
    /// </summary>
    public static int CambioDeTrofeos(int trofeosActuales, bool victoria, int trofeosDelRival)
    {
        if (victoria)
            return trofeosDelRival;

        var perdida = Math.Min(Math.Max(0, trofeosActuales), trofeosDelRival / 2);
        return -perdida;
    }

    /// <summary>
    /// Multiplicador de estadísticas por el bono por nivel: +<c>bonoPorNivel</c> por cada nivel
    /// por encima del 1 (nivel 1 => x1.0, nivel 3 => x1.0 + 2*bono).
    /// </summary>
    public static double MultiplicadorBono(NivelesConfig niveles, int nivel)
    {
        var sobreNivel1 = Math.Max(0, nivel - 1);
        return 1.0 + sobreNivel1 * niveles.BonoPorNivel;
    }

    /// <summary>
    /// Tira el botín de un combate glorioso usando <c>new Random(semilla ^ 0x5EED)</c>. Sólo se
    /// llama si hubo victoria. Realiza <c>tiradas</c> elecciones ponderadas por <c>peso</c>; los
    /// premios con <c>cantidad == 0</c> ("NADA") no entregan nada.
    /// </summary>
    public static List<PremioBotin> TirarBotin(BotinConfig botin, long semilla)
    {
        var premios = new List<PremioBotin>();
        if (botin?.Premios == null || botin.Premios.Count == 0)
            return premios;

        var random = new Random(unchecked((int)((semilla ^ 0x5EED) & 0x7FFFFFFF)));
        var pesoTotal = botin.Premios.Where(p => p.Peso > 0).Sum(p => p.Peso);
        if (pesoTotal <= 0)
            return premios;

        var tiradas = Math.Max(0, botin.Tiradas);
        for (var i = 0; i < tiradas; i++)
        {
            var objetivo = random.Next(0, pesoTotal);
            var acumulado = 0;
            PremioBotin elegido = null!;
            foreach (var premio in botin.Premios)
            {
                if (premio.Peso <= 0) continue;
                acumulado += premio.Peso;
                if (objetivo < acumulado)
                {
                    elegido = premio;
                    break;
                }
            }
            elegido ??= botin.Premios.Last(p => p.Peso > 0);

            // "NADA" (cantidad 0) no entrega nada: no se añade al botín.
            if (elegido.Cantidad <= 0)
                continue;

            premios.Add(new PremioBotin
            {
                Id = elegido.Id,
                Tipo = elegido.Tipo,
                Cantidad = elegido.Cantidad
            });
        }

        return premios;
    }
}

/// <summary>
/// Endpoint autoritativo de desbloqueo de nodos de talento. Lee el árbol de <c>progresion</c>
/// (Remote Config) y el estado <c>Protected</c> real del jugador. Valida existencia, que no esté
/// ya desbloqueado, prerrequisitos, nivel de cuenta mínimo y saldo; descuenta el coste y guarda.
/// </summary>
public sealed partial class Combate
{
    [CloudCodeFunction("DesbloquearNodo")]
    public async Task<object> DesbloquearNodo(IExecutionContext context, IGameApiClient api, string idNodo)
    {
        if (string.IsNullOrWhiteSpace(idNodo))
            return Result(false, "argumentos_invalidos");

        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return Result(false, "sesion_requerida");

        var cfg = await LeerProgresionConfigAsync(api, context);
        var nodo = cfg.Nodos.FirstOrDefault(n =>
            string.Equals(n.Id, idNodo, StringComparison.Ordinal));
        if (nodo == null)
            return Result(false, "nodo_inexistente");

        var (tablaHeroes, rivales, pvp) = await LeerConfigAsync(api, context);
        _ = tablaHeroes; _ = rivales; _ = pvp;

        // Estado Protected autoritativo.
        var protectedItems = await LeerProtectedAsync(api, context, playerId,
            new List<string> { SaldosKey, InventarioKey, ProgresoKey, PerfilKey, OperacionesKey, UltimoCombateKey });
        var protMap = protectedItems.ToDictionary(x => x.Key, StringComparer.Ordinal);

        var saldos = NormalizeBalances(ToObject(protMap, SaldosKey));
        var progreso = ToJObject(ToObject(protMap, ProgresoKey)) ?? new JObject { ["version"] = 1 };
        var perfil = ToJObject(ToObject(protMap, PerfilKey)) ?? new JObject { ["version"] = 1, ["nivel"] = 1, ["experiencia"] = 0 };

        var desbloqueos = (progreso["desbloqueos"] as JArray) ?? new JArray();
        var yaDesbloqueados = desbloqueos.Select(t => (string?)t)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();

        if (yaDesbloqueados.Contains(nodo.Id, StringComparer.Ordinal))
            return Result(false, "nodo_ya_desbloqueado");

        // Prerrequisitos: todos deben estar ya desbloqueados.
        foreach (var req in nodo.Requiere)
        {
            if (!yaDesbloqueados.Contains(req, StringComparer.Ordinal))
                return Result(false, "prerrequisito_faltante");
        }

        // Nivel de cuenta mínimo.
        var nivelCuenta = (int?)(perfil["nivel"] ?? 1) ?? 1;
        if (nivelCuenta < nodo.NivelMinimo)
            return Result(false, "nivel_insuficiente");

        // Saldo suficiente.
        var saldo = GetBalance(saldos, nodo.CostoMoneda);
        if (saldo < nodo.CostoCantidad)
            return Result(false, "fondos_insuficientes");

        // Cobrar y desbloquear.
        SetBalance(saldos, nodo.CostoMoneda, saldo - nodo.CostoCantidad);
        desbloqueos.Add(nodo.Id);
        progreso["desbloqueos"] = desbloqueos;

        var batch = new List<SetItemBody>
        {
            new(SaldosKey, saldos, LockOf(protMap, SaldosKey)!),
            new(ProgresoKey, progreso, LockOf(protMap, ProgresoKey)!),
            new(PerfilKey, perfil, LockOf(protMap, PerfilKey)!),
            new(OperacionesKey, ToObject(protMap, OperacionesKey) ?? new JArray(), LockOf(protMap, OperacionesKey)!),
            new(InventarioKey, NormalizeInventory(ToObject(protMap, InventarioKey)), LockOf(protMap, InventarioKey)!),
            new(UltimoCombateKey, ToObject(protMap, UltimoCombateKey) ?? new JObject(), LockOf(protMap, UltimoCombateKey)!)
        };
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
            code = "nodo_desbloqueado",
            idNodo = nodo.Id,
            costoMoneda = nodo.CostoMoneda,
            costoCantidad = nodo.CostoCantidad,
            saldoRestante = GetBalance(saldos, nodo.CostoMoneda),
            desbloqueos = desbloqueos
        };
    }

    // ------------------------------------------------------------------ config de progresión

    private async Task<ProgresionConfig> LeerProgresionConfigAsync(IGameApiClient api, IExecutionContext context)
    {
        var response = await api.RemoteConfigSettings.AssignSettingsGetAsync(
            context, context.AccessToken, context.ProjectId, context.EnvironmentId,
            null!, new List<string> { "progresion" });
        var token = response.Data?.Configs?.Settings?["progresion"];
        if (token == null)
            return new ProgresionConfig();
        try
        {
            var json = TokenToJson(token);
            return JsonConvert.DeserializeObject<ProgresionConfig>(json!) ?? new ProgresionConfig();
        }
        catch (JsonException)
        {
            return new ProgresionConfig();
        }
    }
}

// ------------------------------------------------------------------ tipos de progresión

public sealed class ProgresionConfig
{
    [JsonProperty("experiencia")] public ExperienciaConfig Experiencia { get; set; } = new();
    [JsonProperty("niveles")] public NivelesConfig Niveles { get; set; } = new();
    [JsonProperty("botin")] public BotinConfig Botin { get; set; } = new();
    [JsonProperty("nodos")] public List<NodoTalento> Nodos { get; set; } = new();
}

public sealed class ExperienciaConfig
{
    [JsonProperty("victoria")] public int Victoria { get; set; } = 50;
    [JsonProperty("derrota")] public int Derrota { get; set; } = 15;
    [JsonProperty("porTurno")] public int PorTurno { get; set; } = 1;
    [JsonProperty("topeTurnos")] public int TopeTurnos { get; set; } = 20;
    [JsonProperty("caidosGanan")] public bool CaidosGanan { get; set; }
}

public sealed class NivelesConfig
{
    [JsonProperty("maximo")] public int Maximo { get; set; } = 10;
    [JsonProperty("costoBase")] public int CostoBase { get; set; } = 100;
    [JsonProperty("bonoPorNivel")] public double BonoPorNivel { get; set; } = 0.05;
}

public sealed class BotinConfig
{
    [JsonProperty("tiradas")] public int Tiradas { get; set; } = 1;
    [JsonProperty("premios")] public List<PremioBotin> Premios { get; set; } = new();
}

public sealed class PremioBotin
{
    [JsonProperty("id")] public string Id { get; set; } = string.Empty;
    [JsonProperty("tipo")] public string Tipo { get; set; } = "objeto";
    [JsonProperty("cantidad")] public int Cantidad { get; set; }
    [JsonProperty("peso")] public int Peso { get; set; }
}

public sealed class NodoTalento
{
    [JsonProperty("id")] public string Id { get; set; } = string.Empty;
    [JsonProperty("nombre")] public string Nombre { get; set; } = string.Empty;
    [JsonProperty("costoMoneda")] public string CostoMoneda { get; set; } = "ORO";
    [JsonProperty("costoCantidad")] public int CostoCantidad { get; set; }
    [JsonProperty("nivelMinimo")] public int NivelMinimo { get; set; } = 1;
    [JsonProperty("requiere")] public List<string> Requiere { get; set; } = new();
}
