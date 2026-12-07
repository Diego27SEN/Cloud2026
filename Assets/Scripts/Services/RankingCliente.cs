using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.Core;
using Unity.Services.CloudCode;
using Unity.Services.Leaderboards;
using Unity.Services.Leaderboards.Exceptions;
using Unity.Services.Leaderboards.Models;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;
using LeaderboardsSdk = Unity.Services.Leaderboards.LeaderboardsService;

namespace Cloud2026.Services
{
    /// <summary>
    /// Cliente del ranking de trofeos (Lab 11). El servidor (Cloud Code) es la única autoridad
    /// sobre los trofeos: los calcula, los persiste en Cloud Save y los publica en la tabla
    /// <c>trofeos_dvsc</c>. Este cliente sólo LEE el ranking y la vista de temporada; nunca
    /// envía su propio puntaje ni calcula trofeos.
    ///
    /// Se sigue el patrón de <see cref="RivalesCliente"/>: la vista de temporada se lee como
    /// JObject y se interpretan los campos conocidos a mano, para no romper si el servidor
    /// añade columnas.
    /// </summary>
    public sealed class RankingCliente
    {
        public const string Modulo = "Tienda";
        public const string TablaTrofeos = "trofeos_dvsc";
        private const string FuncionVistaTemporada = "VistaTemporada";

        /// <summary>
        /// Lee las primeras <paramref name="cantidad"/> posiciones de la tabla de trofeos.
        /// Devuelve una lista vacía si no hay entradas o si falla la lectura.
        /// </summary>
        public async Task<List<FilaRanking>> RefrescarTopAsync(int cantidad = 10)
        {
            var filas = new List<FilaRanking>();
            try
            {
                var pagina = await LeaderboardsSdk.Instance.GetScoresAsync(
                    TablaTrofeos,
                    new GetScoresOptions { Offset = 0, Limit = cantidad });

                if (pagina?.Results != null)
                    foreach (var e in pagina.Results)
                        filas.Add(Convertir(e));

                Debug.Log($"[RankingCliente] Top {cantidad}: {filas.Count} entradas (total {pagina?.Total}).");
            }
            catch (LeaderboardsException ex)
            {
                Debug.LogError($"[RankingCliente] Error del SDK al leer el top ({ex.Reason}): {ex.Message}");
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[RankingCliente] Error de conexión al leer el top ({ex.ErrorCode}): {ex.Message}");
            }
            return filas;
        }

        /// <summary>
        /// Lee la posición del jugador actual. Devuelve null si el jugador aún no está
        /// clasificado (el servidor responde con "entrada no encontrada").
        /// </summary>
        public async Task<FilaRanking> ObtenerPosicionPropiaAsync()
        {
            try
            {
                var entrada = await LeaderboardsSdk.Instance.GetPlayerScoreAsync(TablaTrofeos);
                return Convertir(entrada);
            }
            catch (LeaderboardsException ex) when (ex.Reason == LeaderboardsExceptionReason.EntryNotFound
                                                   || ex.Reason == LeaderboardsExceptionReason.NotFound)
            {
                Debug.Log("[RankingCliente] El jugador aún no tiene entrada en la tabla (sin clasificar).");
                return null;
            }
            catch (LeaderboardsException ex)
            {
                Debug.LogError($"[RankingCliente] Error del SDK al leer la posición propia ({ex.Reason}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[RankingCliente] Error de conexión al leer la posición propia ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Lee la posición del jugador actual junto a sus vecinos (hasta ±<paramref name="rango"/>
        /// a cada lado). Devuelve una lista centrada en el propio jugador; vacía si no está
        /// clasificado o si falla la lectura.
        /// </summary>
        public async Task<List<FilaRanking>> ObtenerVecinosAsync(int rango = 5)
        {
            var filas = new List<FilaRanking>();
            try
            {
                var scores = await LeaderboardsSdk.Instance.GetPlayerRangeAsync(
                    TablaTrofeos,
                    new GetPlayerRangeOptions { RangeLimit = rango });

                if (scores?.Results != null)
                    foreach (var e in scores.Results)
                        filas.Add(Convertir(e));

                Debug.Log($"[RankingCliente] Vecinos (±{rango}): {filas.Count} entradas alrededor del jugador.");
            }
            catch (LeaderboardsException ex) when (ex.Reason == LeaderboardsExceptionReason.EntryNotFound
                                                   || ex.Reason == LeaderboardsExceptionReason.NotFound)
            {
                Debug.Log("[RankingCliente] Sin vecinos: el jugador aún no está clasificado.");
            }
            catch (LeaderboardsException ex)
            {
                Debug.LogError($"[RankingCliente] Error del SDK al leer vecinos ({ex.Reason}): {ex.Message}");
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[RankingCliente] Error de conexión al leer vecinos ({ex.ErrorCode}): {ex.Message}");
            }
            return filas;
        }

        /// <summary>
        /// Pide al servidor la vista de temporada autoritativa: nombre, cierre, segundos
        /// restantes, tier, premio, puesto y trofeos del jugador. El servidor decide todo;
        /// el cliente sólo muestra.
        /// </summary>
        public async Task<VistaTemporada> VistaTemporadaAsync()
        {
            try
            {
                var json = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, FuncionVistaTemporada, new Dictionary<string, object>());
                return InterpretarVista(json);
            }
            catch (CloudCodeException ex)
            {
                Debug.LogError($"[RankingCliente] Error de Cloud Code al pedir la vista de temporada ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[RankingCliente] Error de conexión al pedir la vista de temporada ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        private static FilaRanking Convertir(LeaderboardEntry e)
        {
            if (e == null) return null;
            return new FilaRanking
            {
                playerId = e.PlayerId,
                nombre = e.PlayerName,
                puesto = e.Rank + 1,
                trofeos = (int)e.Score,
                tier = e.Tier
            };
        }

        private static VistaTemporada InterpretarVista(Newtonsoft.Json.Linq.JObject json)
        {
            if (json == null) return null;

            return new VistaTemporada
            {
                success = (bool?)json["success"] ?? true,
                code = (string?)json["code"] ?? string.Empty,
                nombre = (string?)json["nombre"] ?? string.Empty,
                tabla = (string?)json["tabla"] ?? TablaTrofeos,
                puesto = (int?)json["puesto"] ?? 0,
                trofeos = (int?)json["trofeos"] ?? 0,
                tier = (string?)json["tier"],
                premio = (string?)json["premio"],
                cierreUtc = (string?)json["cierreUtc"],
                segundosRestantes = (long?)json["segundosRestantes"] ?? 0,
                horaServidorUtc = (string?)json["horaServidorUtc"]
            };
        }
    }

    /// <summary>Una fila del ranking (puesto 1-based, nombre, trofeos y tier).</summary>
    public sealed class FilaRanking
    {
        public string playerId;
        public string nombre;
        public int puesto;
        public int trofeos;
        public string tier;
    }

    /// <summary>Vista de temporada devuelta por Tienda.VistaTemporada (interpretada a mano desde JSON).</summary>
    public sealed class VistaTemporada
    {
        public bool success;
        public string code;
        public string nombre;
        public string tabla;
        public int puesto;
        public int trofeos;
        public string tier;
        public string premio;
        public string cierreUtc;
        public long segundosRestantes;
        public string horaServidorUtc;
    }
}
