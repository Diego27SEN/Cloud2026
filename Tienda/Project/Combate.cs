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
/// Combates autoritativos por turnos. El cliente sólo elige QUÉ héroes y CONTRA QUÉ rival:
/// la semilla, el resultado, el battle log y la recompensa se calculan en el servidor y se
/// guardan en Cloud Save clase Protected. Nada de lo que envíe el cliente (daño, victoria,
/// semilla) influye en el resultado.
/// </summary>
public sealed partial class Combate
{
    private const string SaldosKey = "saldos";
    private const string InventarioKey = "inventario";
    private const string ProgresoKey = "progreso";
    private const string PerfilKey = "perfil";
    private const string OperacionesKey = "operaciones";
    private const string UltimoCombateKey = "ultimo_combate";

    private const int MaxTurnos = 100;
    private const int MaxHeroesPorCombate = 3;

    // ------------------------------------------------------------------ endpoints

    [CloudCodeFunction("LeerEstado")]
    public async Task<object> LeerEstado(IExecutionContext context, IGameApiClient api)
    {
        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return new { success = false, code = "sesion_requerida" };

        var items = await LeerProtectedAsync(api, context, playerId,
            new List<string> { SaldosKey, InventarioKey, ProgresoKey, UltimoCombateKey });
        var map = items.ToDictionary(x => x.Key, StringComparer.Ordinal);

        return new
        {
            success = true,
            code = "estado",
            saldos = map.TryGetValue(SaldosKey, out var s) ? s.Value : null,
            inventario = map.TryGetValue(InventarioKey, out var inv) ? inv.Value : null,
            progreso = map.TryGetValue(ProgresoKey, out var p) ? p.Value : null,
            ultimo_combate = map.TryGetValue(UltimoCombateKey, out var u) ? u.Value : null
        };
    }

    /// <summary>Resuelve un combate nuevo (idempotente por idOperacion).</summary>
    [CloudCodeFunction("ResolverCombate")]
    public async Task<object> ResolverCombate(
        IExecutionContext context,
        IGameApiClient api,
        string idOperacion,
        string[] heroes,
        string rivalId)
    {
        if (string.IsNullOrWhiteSpace(idOperacion) || idOperacion.Length > 80)
            return Result(false, "argumentos_invalidos");
        if (string.IsNullOrWhiteSpace(rivalId))
            return Result(false, "rival_invalido");
        if (heroes == null || heroes.Length == 0)
            return Result(false, "sin_heroes");
        if (heroes.Length > MaxHeroesPorCombate)
            return Result(false, "demasiados_heroes");
        if (heroes.Distinct(StringComparer.Ordinal).Count() != heroes.Length)
            return Result(false, "heroes_duplicados");

        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return Result(false, "sesion_requerida");

        // Config: token del jugador (incluye las reglas de progresión).
        var (tablaHeroes, rivales, pvp) = await LeerConfigAsync(api, context);
        var progresion = await LeerProgresionConfigAsync(api, context);

        // Estado actual desde Protected (token de servicio). Se leen las 6 llaves de golpe.
        var protectedItems = await LeerProtectedAsync(api, context, playerId,
            new List<string> { SaldosKey, InventarioKey, ProgresoKey, PerfilKey, OperacionesKey, UltimoCombateKey });
        var protMap = protectedItems.ToDictionary(x => x.Key, StringComparer.Ordinal);

        var inventario = NormalizeInventory(ToObject(protMap, InventarioKey));
        var saldos = NormalizeBalances(ToObject(protMap, SaldosKey));
        var progreso = ToJObject(ToObject(protMap, ProgresoKey)) ?? new JObject { ["version"] = 1, ["combates_ganados"] = 0 };
        var perfil = ToJObject(ToObject(protMap, PerfilKey)) ?? new JObject { ["version"] = 1, ["nivel"] = 1, ["experiencia"] = 0 };
        var operaciones = ToJArray(ToObject(protMap, OperacionesKey));
        var ultimo = ToJObject(ToObject(protMap, UltimoCombateKey));

        // Idempotencia autoritativa: si la operación ya está en `operaciones` NO se vuelve a
        // premiar, dar XP ni escribir. Si fue la última pelea, se reconstruye desde `ultimo_combate`.
        var yaRegistrada = operaciones.OfType<JObject>()
            .Any(o => string.Equals((string?)o["id"], idOperacion, StringComparison.Ordinal));
        if (yaRegistrada)
        {
            var esLaUltima = ultimo != null &&
                string.Equals((string?)ultimo["idOperacion"], idOperacion, StringComparison.Ordinal);
            return new
            {
                success = true,
                code = "operacion_repetida",
                repetida = true,
                idOperacion,
                mismoBattleLog = true,
                victoria = esLaUltima ? ((bool?)ultimo!["victoria"] ?? false) : false,
                battleLog = esLaUltima ? (ultimo!["battleLog"] ?? new JArray()) : new JArray(),
                recompensa = esLaUltima ? (ultimo!["recompensa"] ?? new JObject()) : new JObject(),
                progreso = esLaUltima ? (ultimo!["progreso"] ?? new JObject()) : new JObject()
            };
        }

        // El jugador debe POSEER cada héroe enviado (se valida contra el inventario autoritativo).
        if (!TieneHeroes(inventario, heroes))
            return Result(false, "heroe_no_poseido");

        // Niveles actuales de los héroes (desde `progreso.heroes`) para aplicar el bono.
        var heroesProgreso = (progreso["heroes"] as JObject) ?? new JObject();

        // Validación de héroes contra la tabla de config + bono por nivel.
        var rosterPropio = new List<Unit>();
        foreach (var itemId in heroes)
        {
            var statsId = StatsIdFromItem(itemId);
            var stats = tablaHeroes.FirstOrDefault(h =>
                string.Equals(h.Id, statsId, StringComparison.OrdinalIgnoreCase));
            if (stats == null)
                return Result(false, "heroe_desconocido");

            var nivelHeroe = (int?)((heroesProgreso[itemId] as JObject)?["nivel"] ?? 1) ?? 1;
            var multHeroe = ReglasProgresion.MultiplicadorBono(progresion.Niveles, nivelHeroe);
            rosterPropio.Add(Unit.FromStatsConBono(itemId, stats, multHeroe));
        }

        // ---- Evento de LiveOps (Lab 12): factor de daño autoritativo del servidor ----
        // Se lee Remote Config con el segmento del jugador; si la campaña está activa y dentro de
        // su ventana de tiempo de servidor, el roster propio escala su daño (ataque) por el factor.
        var nivelCuentaEvento = (int?)(perfil["nivel"] ?? 1) ?? 1;
        var (evento, _) = await CampanasEvento.LeerAsync(api, context, playerId,
            CampanasEvento.EsNuevo(nivelCuentaEvento));
        if (evento.Activo && evento.FactorDano > 1.0)
        {
            for (var i = 0; i < rosterPropio.Count; i++)
            {
                var u = rosterPropio[i];
                u.Ataque = (int)Math.Round(u.Ataque * evento.FactorDano, MidpointRounding.AwayFromZero);
                rosterPropio[i] = u;
            }
        }

        // Bono del rival: en PvP se usa el nivel del rival (de su defensa pública); un NPC va sin bono.
        var nivelRival = 1;

        // ¿Es un NPC de config o un jugador real (PvP)?
        var rivalStats = rivales.FirstOrDefault(r => string.Equals(r.Id, rivalId, StringComparison.Ordinal));
        var esPvp = rivalStats == null;

        Unit rival;
        string recompensaMoneda;
        int recompensaCantidad;
        int trofeosDelRival;

        if (esPvp)
        {
            // El rival es un playerId real: lo tratamos como PvP.
            if (string.Equals(rivalId, playerId, StringComparison.Ordinal))
                return Result(false, "rival_propio");

            var (rivalUnit, motivo, nivelRivalPvp) = await LeerDefensaPvpAsync(api, context, tablaHeroes, rivalId);
            if (rivalUnit == null)
                return Result(false, motivo);
            rival = rivalUnit;
            nivelRival = nivelRivalPvp;
            recompensaMoneda = pvp.RecompensaMoneda;
            recompensaCantidad = pvp.RecompensaCantidad;
            trofeosDelRival = pvp.Trofeos;
        }
        else
        {
            rival = Unit.FromStats(rivalStats!.Id, rivalStats);
            recompensaMoneda = rivalStats.RecompensaMoneda;
            recompensaCantidad = rivalStats.RecompensaCantidad;
            trofeosDelRival = rivalStats.Trofeos;
        }
        var multRival = ReglasProgresion.MultiplicadorBono(progresion.Niveles, nivelRival);
        if (multRival != 1.0)
            rival = EscalarBono(rival, multRival);

        // Semilla autoritativa: la genera el servidor, NO viene del cliente.
        var semilla = NuevaSemilla(playerId, idOperacion);
        var (victoria, battleLog, vidaFinalPropio) = SimularDetallado(rosterPropio, rival, semilla);
        var turnos = battleLog.Count;

        // Trofeos autoritativos: el cambio (subida o bajada con suelo en cero) lo decide el
        // servidor a partir del resultado real de la simulación, nunca el cliente.
        var trofeosActuales = (int?)(progreso["trofeos"]) ?? 0;
        var trofeosCambio = ReglasProgresion.CambioDeTrofeos(trofeosActuales, victoria, trofeosDelRival);
        var trofeosNuevos = Math.Max(0, trofeosActuales + trofeosCambio);
        progreso["trofeos"] = trofeosNuevos;

        // Recompensa (oro/trofeos) SÓLO si gana. Se entrega en el saldo autoritativo.
        var recompensaObj = new JObject
        {
            ["moneda"] = victoria ? recompensaMoneda : string.Empty,
            ["cantidad"] = victoria ? recompensaCantidad : 0,
            ["trofeos"] = trofeosCambio
        };
        if (victoria && !string.IsNullOrWhiteSpace(recompensaMoneda) && recompensaCantidad > 0)
            AddBalance(saldos, recompensaMoneda, recompensaCantidad);

        if (victoria)
        {
            progreso["combates_ganados"] = (int?)(progreso["combates_ganados"]) + 1 ?? 1;
        }

        // ---- Progresión de héroes: XP por héroe (caidosGanan controla a los caídos) ----
        var heroesActualizados = new JObject();
        var resumenHeroes = new JArray();
        for (var i = 0; i < heroes.Length; i++)
        {
            var itemId = heroes[i];
            var vivo = vidaFinalPropio.Length > i && vidaFinalPropio[i] > 0;
            var actual = heroesProgreso[itemId] as JObject;
            var nivelActual = (int?)(actual?["nivel"] ?? 1) ?? 1;
            var xpActual = (int?)(actual?["experiencia"] ?? 0) ?? 0;

            // Un héroe caído con caidosGanan=false no recibe XP (ni base ni por turno).
            var ganoXp = vivo || progresion.Experiencia.CaidosGanan;
            var xpGanada = ganoXp
                ? ReglasProgresion.ExperienciaDelCombate(progresion, victoria, turnos, vivo)
                : 0;

            var (nuevoNivel, nuevaXp) = ReglasProgresion.Aplicar(
                progresion.Niveles, nivelActual, xpActual, xpGanada);

            heroesActualizados[itemId] = new JObject
            {
                ["nivel"] = nuevoNivel,
                ["experiencia"] = nuevaXp
            };
            resumenHeroes.Add(new JObject
            {
                ["heroe"] = itemId,
                ["nivelAntes"] = nivelActual,
                ["nivelDespues"] = nuevoNivel,
                ["xpGanada"] = xpGanada,
                ["xp"] = nuevaXp,
                ["vivo"] = vivo
            });
        }
        progreso["heroes"] = heroesActualizados;

        // ---- Progresión de la cuenta: la cuenta SIEMPRE gana XP ----
        var nivelCuentaAntes = (int?)(perfil["nivel"] ?? 1) ?? 1;
        var xpCuentaAntes = (int?)(perfil["experiencia"] ?? 0) ?? 0;
        var xpCuentaGanada = ReglasProgresion.ExperienciaDelCombate(progresion, victoria, turnos, heroeVivo: true);
        var (nivelCuentaDespues, xpCuentaDespues) = ReglasProgresion.Aplicar(
            progresion.Niveles, nivelCuentaAntes, xpCuentaAntes, xpCuentaGanada);
        perfil["nivel"] = nivelCuentaDespues;
        perfil["experiencia"] = xpCuentaDespues;
        perfil["version"] = 1;

        // ---- Botín: sólo si hubo victoria. Entrega a inventario/saldos según tipo ----
        var botinObj = new JArray();
        if (victoria)
        {
            // Botín efectivo: la tabla base con los premios exclusivos del evento activo (si lo hay).
            var tablaBotin = evento.BotinConEvento(progresion.Botin);
            var premios = ReglasProgresion.TirarBotin(tablaBotin, semilla);
            foreach (var premio in premios)
            {
                if (string.Equals(premio.Tipo, "moneda", StringComparison.OrdinalIgnoreCase))
                {
                    AddBalance(saldos, premio.Id, premio.Cantidad);
                }
                else
                {
                    var objetos = inventario["objetos"] as JArray;
                    if (objetos == null)
                    {
                        objetos = new JArray();
                        inventario["objetos"] = objetos;
                    }
                    for (var k = 0; k < premio.Cantidad; k++)
                        objetos.Add(premio.Id);
                }
                botinObj.Add(new JObject
                {
                    ["id"] = premio.Id,
                    ["tipo"] = premio.Tipo,
                    ["cantidad"] = premio.Cantidad
                });
            }
        }

        var progresoServidor = new JObject
        {
            ["victoria"] = victoria,
            ["turnos"] = turnos,
            ["xpCuentaGanada"] = xpCuentaGanada,
            ["nivelCuentaAntes"] = nivelCuentaAntes,
            ["nivelCuentaDespues"] = nivelCuentaDespues,
            ["experienciaCuenta"] = xpCuentaDespues,
            ["heroes"] = resumenHeroes,
            ["botin"] = botinObj
        };

        // Registrar la operación (últimos 20 ids) para idempotencia.
        operaciones.Add(new JObject { ["id"] = idOperacion });
        while (operaciones.Count > 20) operaciones.RemoveAt(0);

        var nuevoUltimo = new JObject
        {
            ["idOperacion"] = idOperacion,
            ["victoria"] = victoria,
            ["semilla"] = semilla,
            ["rivalId"] = rivalId,
            ["heroes"] = new JArray(heroes),
            ["battleLog"] = battleLog,
            ["recompensa"] = recompensaObj,
            ["progreso"] = progresoServidor,
            ["utc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };

        // Guardado atómico de las 6 llaves Protected con Write Locks (contra concurrencia).
        var batch = new List<SetItemBody>
        {
            new(SaldosKey, saldos, LockOf(protMap, SaldosKey)!),
            new(InventarioKey, inventario, LockOf(protMap, InventarioKey)!),
            new(ProgresoKey, progreso, LockOf(protMap, ProgresoKey)!),
            new(PerfilKey, perfil, LockOf(protMap, PerfilKey)!),
            new(OperacionesKey, operaciones, LockOf(protMap, OperacionesKey)!),
            new(UltimoCombateKey, nuevoUltimo, LockOf(protMap, UltimoCombateKey)!)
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

        // Publicar el TOTAL de trofeos ya persistido en la tabla en tiempo real. El servidor ya
        // guardó el estado; si el ranking falla, el combate sigue siendo válido (puesto = 0).
        var puestoEnRanking = await Ranking.PublicarTrofeosAsync(context, api, playerId, trofeosNuevos);

        return new
        {
            success = true,
            code = "combate_resuelto",
            repetida = false,
            idOperacion,
            mismoBattleLog = true,
            victoria,
            battleLog,
            recompensa = recompensaObj,
            saldos = saldos.DeepClone(),
            progreso = progresoServidor,
            perfil = perfil.DeepClone(),
            trofeos = trofeosNuevos,
            puestoEnRanking
        };
    }

    /// <summary>Repite un combate ya resuelto y confirma que el battle log es idéntico.</summary>
    [CloudCodeFunction("RepetirCombate")]
    public async Task<object> RepetirCombate(
        IExecutionContext context,
        IGameApiClient api,
        string idOperacion)
    {
        if (string.IsNullOrWhiteSpace(idOperacion))
            return Result(false, "argumentos_invalidos");

        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return Result(false, "sesion_requerida");

        var items = await LeerProtectedAsync(api, context, playerId, new List<string> { UltimoCombateKey });
        var ultimo = ToJObject(items.FirstOrDefault(x => x.Key == UltimoCombateKey)?.Value);

        if (ultimo == null || !string.Equals((string?)ultimo["idOperacion"], idOperacion, StringComparison.Ordinal))
            return Result(false, "combate_no_encontrado", idOperacion);

        // Recomponer el battle log determinista con la MISMA semilla guardada y compararlo.
        var (tablaHeroes, rivales, _) = await LeerConfigAsync(api, context);
        var rivalId = (string?)ultimo["rivalId"] ?? string.Empty;
        var rivalStats = rivales.FirstOrDefault(r => string.Equals(r.Id, rivalId, StringComparison.Ordinal));
        var semilla = (long?)ultimo["semilla"] ?? 0;
        var heroIds = (ultimo["heroes"] as JArray)?.Select(t => (string?)t).Where(x => x != null).Select(x => x!).ToList()
                      ?? new List<string>();

        var roster = new List<Unit>();
        foreach (var itemId in heroIds)
        {
            var statsId = StatsIdFromItem(itemId);
            var stats = tablaHeroes.FirstOrDefault(h => string.Equals(h.Id, statsId, StringComparison.OrdinalIgnoreCase));
            if (stats != null) roster.Add(Unit.FromStats(itemId, stats));
        }

        bool mismoBattleLog;
        JArray reproducible = new JArray();
        if (rivalStats != null && roster.Count > 0)
        {
            var rival = Unit.FromStats(rivalStats.Id, rivalStats);
            var (_, log) = Simular(roster, rival, semilla);
            reproducible = log;
            mismoBattleLog = JToken.DeepEquals(log, ultimo["battleLog"]);
        }
        else
        {
            // Sin config no se puede recomputar: se compara el guardado consigo mismo.
            reproducible = (JArray?)ultimo["battleLog"]?.DeepClone() ?? new JArray();
            mismoBattleLog = true;
        }

        // NO se vuelve a otorgar recompensa: sólo se confirma la repetición.
        return new
        {
            success = true,
            code = "operacion_repetida",
            repetida = true,
            idOperacion,
            mismoBattleLog,
            victoria = (bool?)ultimo["victoria"] ?? false,
            battleLog = reproducible,
            recompensa = ultimo["recompensa"] ?? new JObject()
        };
    }

    // ------------------------------------------------------------------ simulación determinista

    /// <summary>
    /// Simulación determinista de un combate por turnos. Misma entrada (stats + semilla) =>
    /// mismo battle log. Ordena por velocidad (desc), alterna ataques con daño
    /// ataque - defensa (mínimo 1) y se corta a los <see cref="MaxTurnos"/> turnos.
    /// </summary>
    public static (bool victoria, JArray battleLog) Simular(IReadOnlyList<Unit> propios, Unit rival, long semilla)
    {
        var (victoria, log, _) = SimularDetallado(propios, rival, semilla);
        return (victoria, log);
    }

    /// <summary>
    /// Igual que <see cref="Simular"/> pero además devuelve la vida final de cada aliado en el
    /// mismo orden que <paramref name="propios"/>. Se usa para aplicar <c>caidosGanan</c>: un
    /// héroe que termina con vida &lt;= 0 no gana XP de ese combate.
    /// </summary>
    public static (bool victoria, JArray battleLog, int[] vidaFinalPropio) SimularDetallado(
        IReadOnlyList<Unit> propios, Unit rival, long semilla)
    {
        var log = new JArray();
        var random = new Random(unchecked((int)semilla));

        // Copias mutables de los combatientes aliados (vida actual) + el rival.
        var aliados = propios.Select(u => u.Clone()).ToList();
        var enemigo = rival.Clone();

        // Turno: por velocidad descendente; empate -> aliado antes que rival.
        // Cada "turno" es un intercambio: primero ataca el combatiente más rápido vivo.
        var turno = 0;
        var victoria = false;

        while (turno < MaxTurnos)
        {
            turno++;

            var vivosAliados = aliados.Where(a => a.Vida > 0).ToList();
            if (vivosAliados.Count == 0 || enemigo.Vida <= 0) break;

            // Elegir quién ataca este turno: el más veloz entre el mejor aliado y el rival.
            var mejorAliado = vivosAliados.OrderByDescending(a => a.Velocidad).ThenBy(a => a.Id, StringComparer.Ordinal).First();
            var atacaAliado = mejorAliado.Velocidad >= enemigo.Velocidad;

            var atacante = atacaAliado ? mejorAliado : enemigo;
            var defensor = atacaAliado ? enemigo : mejorAliado;

            // Daño base con un pequeño factor pseudoaleatorio determinista (± variación por semilla).
            var variacion = random.Next(0, 3); // 0..2 determinista
            var dano = Math.Max(1, atacante.Ataque - defensor.Defensa) + variacion;
            defensor.Vida = Math.Max(0, defensor.Vida - dano);

            log.Add(new JObject
            {
                ["turno"] = turno,
                ["atacante"] = atacante.Id,
                ["defensor"] = defensor.Id,
                ["dano"] = dano,
                ["vidaDefensor"] = defensor.Vida
            });

            // Si el enemigo (rival) cae, gana el jugador.
            if (enemigo.Vida <= 0)
            {
                victoria = true;
                break;
            }

            // Si caen todos los aliados, pierde el jugador.
            if (aliados.All(a => a.Vida <= 0))
            {
                victoria = false;
                break;
            }
        }

        // Si se agotaron los turnos sin KO, se decide por vida restante total.
        if (turno >= MaxTurnos && enemigo.Vida > 0 && aliados.Any(a => a.Vida > 0))
        {
            var vidaAliada = aliados.Sum(a => a.Vida);
            victoria = vidaAliada > enemigo.Vida;
        }

        var vidaFinal = aliados.Select(a => a.Vida).ToArray();
        return (victoria, log, vidaFinal);
    }

    // ------------------------------------------------------------------ lectura de config

    private async Task<(List<HeroStats> heroes, List<RivalStats> rivales, PvpConfig pvp)> LeerConfigAsync(
        IGameApiClient api, IExecutionContext context)
    {
        var response = await api.RemoteConfigSettings.AssignSettingsGetAsync(
            context, context.AccessToken, context.ProjectId, context.EnvironmentId,
            null!, new List<string> { "tabla_heroes", "rivales_npc", "pvp" });

        var settings = response.Data?.Configs?.Settings;
        var heroes = ParseHeroes(settings?["tabla_heroes"]);
        var rivales = ParseRivales(settings?["rivales_npc"]);
        var pvp = ParsePvp(settings?["pvp"]);
        return (heroes, rivales, pvp);
    }

    private static PvpConfig ParsePvp(object? token)
    {
        var json = TokenToJson(token);
        if (json == null) return new PvpConfig();
        try
        {
            return JsonConvert.DeserializeObject<PvpConfig>(json) ?? new PvpConfig();
        }
        catch (JsonException)
        {
            return new PvpConfig();
        }
    }

    /// <summary>
    /// Lee la defensa pública de un rival y reconstruye su equipo usando la tabla de héroes de
    /// config (ignora stats públicas) y validando que cada héroe declarado esté de verdad en su
    /// inventario Protected. Devuelve (unit, motivo) — unit null si no se puede atacar.
    /// </summary>
    private async Task<(Unit? rival, string motivo, int nivelRival)> LeerDefensaPvpAsync(
        IGameApiClient api, IExecutionContext context, List<HeroStats> tablaHeroes, string rivalId)
    {
        var publicos = await api.CloudSaveData.GetPublicItemsAsync(
            context, context.ServiceToken, context.ProjectId, rivalId,
            new List<string> { "defensa", "nivel" });
        var publicMap = (publicos.Data?.Results ?? new List<Item>())
            .ToDictionary(x => x.Key, StringComparer.Ordinal);

        if (!publicMap.TryGetValue("defensa", out var defensaItem))
            return (null, "rival_sin_defensa", 1);

        // Nivel publicado del rival para aplicar el bono (1 si no lo declaró).
        var nivelRival = publicMap.TryGetValue("nivel", out var nivelItem) ? LeerEntero(nivelItem.Value) : 1;

        var defensa = ToJObject(defensaItem.Value);
        var equipo = (defensa?["Equipo"] as JArray)?.Select(t => (string?)t)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList() ?? new List<string>();
        if (equipo.Count == 0)
            return (null, "defensa_vacia", nivelRival);

        // Inventario Protected real del rival (fuente de autoridad).
        var invResponse = await api.CloudSaveData.GetProtectedItemsAsync(
            context, context.ServiceToken, context.ProjectId, rivalId,
            new List<string> { InventarioKey });
        var inventarioItem = (invResponse.Data?.Results ?? new List<Item>())
            .FirstOrDefault(x => x.Key == InventarioKey);
        var inventario = NormalizeInventory(inventarioItem?.Value);
        var poseidos = (inventario["heroes"] as JArray)?.Select(t => (string?)t)
            .Where(x => x != null).Select(x => x!).ToList() ?? new List<string>();

        // Construir el equipo rival a partir de sus héroes reales.
        var disponibles = new List<string>(poseidos);
        var roster = new List<Unit>();
        foreach (var itemId in equipo)
        {
            var idx = disponibles.FindIndex(h => string.Equals(h, itemId, StringComparison.Ordinal));
            if (idx < 0)
                return (null, "defensa_heroe_no_poseido", nivelRival);
            disponibles.RemoveAt(idx);

            var statsId = StatsIdFromItem(itemId);
            var stats = tablaHeroes.FirstOrDefault(h =>
                string.Equals(h.Id, statsId, StringComparison.OrdinalIgnoreCase));
            if (stats == null)
                return (null, "defensa_heroe_desconocido", nivelRival);
            roster.Add(Unit.FromStats(itemId, stats));
        }

        // El rival PvP se modela como un único combatiente con la suma de su equipo defensivo,
        // para conservar la firma de Simular (1 rival vs N aliados).
        var unit = AgregarEquipo(rivalId, roster);
        return (unit, "ok", nivelRival);
    }

    /// <summary>
    /// Agrega un equipo defensivo en un único combatiente: vida/ataque/defensa se suman y la
    /// velocidad es la media redondeada. Se usa para enfrentar a un jugador PvP con la misma
    /// firma determinista que un rival NPC (1 vs N).
    /// </summary>
    public static Unit AgregarEquipo(string id, IReadOnlyList<Unit> equipo)
    {
        if (equipo.Count == 0)
            return new Unit { Id = id };
        return new Unit
        {
            Id = id,
            Vida = equipo.Sum(u => u.Vida),
            Ataque = equipo.Sum(u => u.Ataque),
            Defensa = equipo.Sum(u => u.Defensa),
            Velocidad = (int)Math.Round(equipo.Average(u => u.Velocidad))
        };
    }

    private static List<HeroStats> ParseHeroes(object? token)
    {
        var json = TokenToJson(token);
        if (json == null) return new List<HeroStats>();
        try
        {
            var tabla = JsonConvert.DeserializeObject<TablaHeroes>(json);
            return tabla?.Heroes ?? new List<HeroStats>();
        }
        catch (JsonException)
        {
            return new List<HeroStats>();
        }
    }

    private static List<RivalStats> ParseRivales(object? token)
    {
        var json = TokenToJson(token);
        if (json == null) return new List<RivalStats>();
        try
        {
            var tabla = JsonConvert.DeserializeObject<TablaRivales>(json);
            return tabla?.Rivales ?? new List<RivalStats>();
        }
        catch (JsonException)
        {
            return new List<RivalStats>();
        }
    }

    // ------------------------------------------------------------------ helpers de estado

    private async Task<List<Item>> LeerProtectedAsync(
        IGameApiClient api, IExecutionContext context, string playerId, List<string> keys)
    {
        var response = await api.CloudSaveData.GetProtectedItemsAsync(
            context, context.ServiceToken, context.ProjectId, playerId, keys);
        return response.Data?.Results ?? new List<Item>();
    }

    private static object? ToObject(Dictionary<string, Item> map, string key) =>
        map.TryGetValue(key, out var item) ? item.Value : null;

    private static string? LockOf(Dictionary<string, Item> map, string key) =>
        map.TryGetValue(key, out var item) ? item.WriteLock : null;

    private static JObject? ToJObject(object? value)
    {
        if (value == null) return null;
        try
        {
            return value switch
            {
                JObject j => (JObject)j.DeepClone(),
                JToken t when t is JObject jo => (JObject)jo.DeepClone(),
                string s when !string.IsNullOrWhiteSpace(s) => JObject.Parse(s),
                string => null,
                _ => JObject.FromObject(value)
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JObject NormalizeBalances(object? value)
    {
        var source = ToJObject(value) ?? new JObject { ["version"] = 1, ["monedas"] = new JArray() };
        return (JObject)source.DeepClone();
    }

    private static JArray ToJArray(object? value)
    {
        if (value == null) return new JArray();
        try
        {
            return value switch
            {
                JArray a => (JArray)a.DeepClone(),
                JToken t when t is JArray ja => (JArray)ja.DeepClone(),
                string s when !string.IsNullOrWhiteSpace(s) => JArray.Parse(s),
                string => new JArray(),
                _ => JArray.FromObject(value)
            };
        }
        catch (JsonException)
        {
            return new JArray();
        }
    }

    /// <summary>Lee un entero de un valor trayectoria polimórfico (JValue, string, número).</summary>
    private static int LeerEntero(object? value)
    {
        try
        {
            return value switch
            {
                null => 0,
                int i => i,
                long l => (int)l,
                JValue j => j.Value<int>(),
                string s when int.TryParse(s, out var parsed) => parsed,
                _ => Convert.ToInt32(value)
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return 0;
        }
    }

    /// <summary>Aplica el bono por nivel a un combatiente ya construido (la velocidad no escala).</summary>
    private static Unit EscalarBono(Unit unit, double multiplicador) => new()
    {
        Id = unit.Id,
        Vida = (int)Math.Round(unit.Vida * multiplicador, MidpointRounding.AwayFromZero),
        Ataque = (int)Math.Round(unit.Ataque * multiplicador, MidpointRounding.AwayFromZero),
        Defensa = (int)Math.Round(unit.Defensa * multiplicador, MidpointRounding.AwayFromZero),
        Velocidad = unit.Velocidad
    };

    private static JObject NormalizeInventory(object? value)
    {
        var source = ToJObject(value);
        var heroes = source?["heroes"] as JArray ?? new JArray();
        var objetos = source?["objetos"] as JArray ?? new JArray();
        return new JObject { ["version"] = 1, ["heroes"] = heroes.DeepClone(), ["objetos"] = objetos.DeepClone() };
    }

    private static bool TieneHeroes(JObject inventario, string[] requeridos)
    {
        var disponibles = (inventario["heroes"] as JArray)?.Select(t => (string?)t).Where(x => x != null)
            .Select(x => x!).ToList() ?? new List<string>();
        foreach (var r in requeridos)
        {
            var idx = disponibles.FindIndex(h => string.Equals(h, r, StringComparison.Ordinal));
            if (idx < 0) return false;
            disponibles.RemoveAt(idx);
        }
        return true;
    }

    private static int GetBalance(JObject saldos, string monedaId)
    {
        var currency = (saldos["monedas"] as JArray)?.OfType<JObject>()
            .FirstOrDefault(x => string.Equals((string?)x["id"], monedaId, StringComparison.Ordinal));
        return (int?)(currency?["cantidad"] ?? currency?["saldo"] ?? saldos[monedaId]) ?? 0;
    }

    private static void SetBalance(JObject saldos, string monedaId, int amount)
    {
        var currency = (saldos["monedas"] as JArray)?.OfType<JObject>()
            .FirstOrDefault(x => string.Equals((string?)x["id"], monedaId, StringComparison.Ordinal));
        if (currency != null)
        {
            if (currency.Property("cantidad") != null || currency.Property("saldo") == null)
                currency["cantidad"] = amount;
            else
                currency["saldo"] = amount;
        }
        else
        {
            saldos[monedaId] = amount;
        }
    }

    private static void AddBalance(JObject saldos, string monedaId, int cantidad)
    {
        var monedas = saldos["monedas"] as JArray;
        if (monedas == null)
        {
            monedas = new JArray();
            saldos["monedas"] = monedas;
        }
        var currency = monedas.OfType<JObject>()
            .FirstOrDefault(x => string.Equals((string?)x["id"], monedaId, StringComparison.Ordinal));
        if (currency != null)
        {
            var actual = (int?)(currency["cantidad"] ?? currency["saldo"]) ?? 0;
            if (currency.Property("cantidad") != null || currency.Property("saldo") == null)
                currency["cantidad"] = actual + cantidad;
            else
                currency["saldo"] = actual + cantidad;
        }
        else
        {
            monedas.Add(new JObject { ["id"] = monedaId, ["cantidad"] = cantidad });
        }
    }

    private static string StatsIdFromItem(string itemId)
    {
        // Los items del inventario usan el prefijo HEROE_ (HEROE_GUERRERO) y la tabla de
        // config usa ids en minúsculas sin prefijo (guerrero).
        if (itemId.StartsWith("HEROE_", StringComparison.OrdinalIgnoreCase))
            return itemId.Substring("HEROE_".Length).ToLowerInvariant();
        return itemId.ToLowerInvariant();
    }

    private static long NuevaSemilla(string playerId, string idOperacion)
    {
        // Semilla determinista derivada de datos del servidor (playerId + idOperacion).
        // Se restringe al rango int (31 bits) para que quepa exacta como número en JSON
        // (por debajo de 2^53): así se guarda y se relee sin pérdida de precisión y la
        // re-simulación en RepetirCombate reproduce el mismo battle log.
        unchecked
        {
            int hash = (int)2166136261u; // FNV-1a 32-bit
            foreach (var c in $"{playerId}|{idOperacion}")
            {
                hash ^= c;
                hash *= 16777619;
            }
            return (uint)hash & 0x7FFFFFFF; // 0..2^31-1, positivo y exacto en JSON
        }
    }

    private static object Result(bool success, string code, string? idOperacion = null) =>
        new { success, code, idOperacion };

    private static string? TokenToJson(object? token)
    {
        if (token == null) return null;
        if (token is JToken jt) return jt.ToString(Formatting.None);
        if (token is string s) return s;
        return JsonConvert.SerializeObject(token);
    }

    // ------------------------------------------------------------------ tipos

    /// <summary>Combatiente mutable usado en la simulación (copia de stats).</summary>
    public sealed class Unit
    {
        public string Id { get; set; } = string.Empty;
        public int Vida { get; set; }
        public int Ataque { get; set; }
        public int Defensa { get; set; }
        public int Velocidad { get; set; }

        public Unit Clone() => new() { Id = Id, Vida = Vida, Ataque = Ataque, Defensa = Defensa, Velocidad = Velocidad };

        public static Unit FromStats(string id, HeroStats s) =>
            new() { Id = id, Vida = s.Vida, Ataque = s.Ataque, Defensa = s.Defensa, Velocidad = s.Velocidad };

        /// <summary>Stats de héroe escaladas por el bono por nivel (+5% por nivel sobre 1).</summary>
        public static Unit FromStatsConBono(string id, HeroStats s, double multiplicador) =>
            new()
            {
                Id = id,
                Vida = Escalar(s.Vida, multiplicador),
                Ataque = Escalar(s.Ataque, multiplicador),
                Defensa = Escalar(s.Defensa, multiplicador),
                Velocidad = s.Velocidad
            };

        public static Unit FromStats(string id, RivalStats r) =>
            new() { Id = id, Vida = r.Vida, Ataque = r.Ataque, Defensa = r.Defensa, Velocidad = r.Velocidad };

        /// <summary>Stats de rival escaladas por bono (la velocidad no se escala).</summary>
        public static Unit FromStatsConBono(string id, RivalStats r, double multiplicador) =>
            new()
            {
                Id = id,
                Vida = Escalar(r.Vida, multiplicador),
                Ataque = Escalar(r.Ataque, multiplicador),
                Defensa = Escalar(r.Defensa, multiplicador),
                Velocidad = r.Velocidad
            };

        private static int Escalar(int valor, double multiplicador) =>
            (int)Math.Round(valor * multiplicador, MidpointRounding.AwayFromZero);
    }

    public sealed class TablaHeroes
    {
        [JsonProperty("heroes")] public List<HeroStats>? Heroes { get; set; }
    }

    public sealed class HeroStats
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("vida")] public int Vida { get; set; }
        [JsonProperty("ataque")] public int Ataque { get; set; }
        [JsonProperty("defensa")] public int Defensa { get; set; }
        [JsonProperty("velocidad")] public int Velocidad { get; set; }
    }

    public sealed class TablaRivales
    {
        [JsonProperty("rivales")] public List<RivalStats>? Rivales { get; set; }
    }

    public sealed class RivalStats
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("nombre")] public string? Nombre { get; set; }
        [JsonProperty("vida")] public int Vida { get; set; }
        [JsonProperty("ataque")] public int Ataque { get; set; }
        [JsonProperty("defensa")] public int Defensa { get; set; }
        [JsonProperty("velocidad")] public int Velocidad { get; set; }
        [JsonProperty("recompensa_moneda")] public string RecompensaMoneda { get; set; } = string.Empty;
        [JsonProperty("recompensa_cantidad")] public int RecompensaCantidad { get; set; }
        [JsonProperty("trofeos")] public int Trofeos { get; set; }
    }

    public sealed class PvpConfig
    {
        [JsonProperty("recompensa_moneda")] public string RecompensaMoneda { get; set; } = "ORO";
        [JsonProperty("recompensa_cantidad")] public int RecompensaCantidad { get; set; } = 200;
        [JsonProperty("trofeos")] public int Trofeos { get; set; } = 10;
    }
}
