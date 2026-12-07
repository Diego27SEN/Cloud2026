using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.Core;
using Unity.Services.CloudCode;
using Unity.Services.CloudSave;
using Unity.Services.CloudSave.Models.Data.Player;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;
using CloudSaveSdk = Unity.Services.CloudSave.CloudSaveService;

namespace Cloud2026.Services
{
    /// <summary>
    /// Claves de Cloud Save usadas por el sistema de rivales PvP. Son públicas: cualquiera
    /// puede leerlas para atacar, pero sólo el dueño de la sesión puede escribirlas (y aun así
    /// el servidor vuelve a validar contra el inventario Protected antes de aceptar un ataque).
    /// </summary>
    public static class Llaves
    {
        public const string Defensa = "defensa";
        public const string Nivel = "nivel";
    }

    /// <summary>
    /// Defensa PvP que un jugador publica para que otros puedan retarlo. Sólo declara QUÉ héroes
    /// forman la defensa y el nivel del jugador: las estadísticas NO se publican (el servidor las
    /// toma de la tabla de héroes de Remote Config y valida contra el inventario Protected real).
    /// </summary>
    [Serializable]
    public sealed class DefensaPublica
    {
        public string Nombre;
        public List<string> Equipo = new();
        public int Nivel;
    }

    /// <summary>
    /// Cliente del sistema de rivales (Lab 09). Publica/lee la defensa pública de un jugador y
    /// pide al servidor (Tienda.BuscarRival) un rival real mediante el índice público de nivel.
    /// No busca ni elige rivales localmente: eso lo decide Cloud Code.
    /// </summary>
    public sealed class RivalesCliente
    {
        public const string Modulo = "Tienda";
        private const string FuncionBuscarRival = "BuscarRival";

        /// <summary>
        /// Publica la defensa y el nivel del jugador actual en una sola llamada a Cloud Save
        /// con clase de acceso pública. Devuelve true si el servidor aceptó la escritura.
        /// </summary>
        public async Task<bool> PublicarDefensaAsync(string nombre, IReadOnlyList<string> equipo, int nivel)
        {
            try
            {
                var defensa = new DefensaPublica
                {
                    Nombre = nombre,
                    Equipo = new List<string>(equipo ?? Array.Empty<string>()),
                    Nivel = nivel
                };

                await CloudSaveSdk.Instance.Data.Player.SaveAsync(
                    new Dictionary<string, object>
                    {
                        [Llaves.Defensa] = JsonUtility.ToJson(defensa),
                        [Llaves.Nivel] = nivel
                    },
                    new Unity.Services.CloudSave.Models.Data.Player.SaveOptions(new PublicWriteAccessClassOptions()));

                Debug.Log($"[RivalesCliente] Defensa publicada (nivel {nivel}, {defensa.Equipo.Count} héroes).");
                return true;
            }
            catch (CloudSaveValidationException ex)
            {
                Debug.LogError($"[RivalesCliente] Defensa rechazada por Cloud Save: {ex.Message}");
                return false;
            }
            catch (CloudSaveException ex)
            {
                Debug.LogError($"[RivalesCliente] Error de Cloud Save al publicar defensa ({ex.Reason}): {ex.Message}");
                return false;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[RivalesCliente] Error de conexión al publicar defensa ({ex.ErrorCode}): {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Lee la defensa pública de OTRO jugador usando su playerId como clase de lectura
        /// pública. Devuelve null si ese jugador no publicó defensa.
        /// </summary>
        public async Task<DefensaPublica> LeerDefensaDeAsync(string playerId)
        {
            try
            {
                var datos = await CloudSaveSdk.Instance.Data.Player.LoadAsync(
                    new HashSet<string> { Llaves.Defensa },
                    new Unity.Services.CloudSave.Models.Data.Player.LoadOptions(new PublicReadAccessClassOptions(playerId)));

                if (!datos.TryGetValue(Llaves.Defensa, out var item))
                {
                    Debug.Log($"[RivalesCliente] {playerId} no tiene defensa pública.");
                    return null;
                }

                return JsonUtility.FromJson<DefensaPublica>(item.Value.GetAsString());
            }
            catch (CloudSaveException ex)
            {
                Debug.LogError($"[RivalesCliente] Error de Cloud Save al leer defensa de {playerId} ({ex.Reason}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[RivalesCliente] Error de conexión al leer defensa de {playerId} ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Pide al servidor un rival real mediante el índice público de nivel. La franja, la
        /// exclusión del propio jugador y la elección del rival las decide Cloud Code.
        ///
        /// El SDK deserializa la respuesta de forma estricta por tipo, así que en vez de mapear
        /// a un DTO (que fallaría si el servidor añade o quita campos) se lee como JObject y se
        /// interpretan los campos conocidos a mano.
        /// </summary>
        public async Task<ResultadoBuscarRival> BuscarRivalAsync()
        {
            try
            {
                var json = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, FuncionBuscarRival, new Dictionary<string, object>());
                return Interpretar(json);
            }
            catch (CloudCodeException ex)
            {
                Debug.LogError($"[RivalesCliente] Error de Cloud Code al buscar rival ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[RivalesCliente] Error de conexión al buscar rival ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        private static ResultadoBuscarRival Interpretar(Newtonsoft.Json.Linq.JObject json)
        {
            if (json == null) return null;

            var resultado = new ResultadoBuscarRival
            {
                success = (bool?)json["success"] ?? false,
                code = (string?)json["code"] ?? string.Empty,
                hubo = (bool?)json["hubo"] ?? false,
                franja = (int?)json["franja"] ?? 0,
                candidatos = (int?)json["candidatos"] ?? 0,
                consultas = (int?)json["consultas"] ?? 0,
                lecturasConsumidas = (int?)json["lecturasConsumidas"] ?? 0,
                mensaje = (string?)json["mensaje"]
            };

            if (json["rival"] is Newtonsoft.Json.Linq.JObject rival)
            {
                resultado.rival = new RivalEncontrado
                {
                    id = (string?)rival["id"],
                    nivel = (int?)rival["nivel"] ?? 0,
                    defensa = (int?)rival["defensa"] ?? 0
                };
            }

            return resultado;
        }
    }

    /// <summary>Respuesta de Tienda.BuscarRival (interpretada a mano desde JSON).</summary>
    public sealed class ResultadoBuscarRival
    {
        public bool success;
        public string code;
        public bool hubo;
        public int franja;
        public int candidatos;
        public int consultas;
        public int lecturasConsumidas;
        public RivalEncontrado rival;
        public string mensaje;
    }

    /// <summary>Datos del rival elegido por el servidor.</summary>
    [Serializable]
    public sealed class RivalEncontrado
    {
        public string id;
        public int nivel;
        public int defensa;
    }
}
