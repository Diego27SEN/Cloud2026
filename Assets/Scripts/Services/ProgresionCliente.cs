using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.Core;
using Unity.Services.CloudCode;
using Unity.Services.CloudSave;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;
using CloudSaveSdk = Unity.Services.CloudSave.CloudSaveService;

namespace Cloud2026.Services
{
    /// <summary>
    /// Cliente del sistema de progresión (Lab 10). El servidor es la única autoridad sobre XP,
    /// niveles, bono por nivel, botín y coste de talentos: este cliente sólo pide y muestra el
    /// resultado. No calcula nada que afecte al valor del juego.
    ///
    /// Se usa el patrón de <see cref="RivalesCliente"/>: se lee la respuesta como JObject y se
    /// interpretan los campos conocidos a mano, para no romper si el servidor añade campos.
    /// </summary>
    public sealed class ProgresionCliente
    {
        public const string Modulo = "Tienda";
        private const string FuncionDesbloquearNodo = "DesbloquearNodo";

        /// <summary>
        /// Pide al servidor desbloquear un nodo de talento. El servidor valida existencia,
        /// prerrequisitos, nivel de cuenta y saldo, cobra el coste y guarda el estado.
        /// </summary>
        public async Task<ResultadoNodo> DesbloquearNodoAsync(string idNodo)
        {
            try
            {
                var json = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, FuncionDesbloquearNodo, new Dictionary<string, object> { ["idNodo"] = idNodo });
                return InterpretarNodo(json);
            }
            catch (CloudCodeException ex)
            {
                Debug.LogError($"[ProgresionCliente] Error de Cloud Code al desbloquear nodo ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[ProgresionCliente] Error de conexión al desbloquear nodo ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Lee el perfil de progresión del jugador actual (nivel de cuenta y experiencia) desde
        /// el estado Protected autoritativo. Sólo LEE: no calcula ni modifica nada.
        /// </summary>
        public async Task<PerfilProgresion> LeerPerfilAsync()
        {
            try
            {
                var datos = await CloudSaveSdk.Instance.Data.Player.LoadAsync(
                    new HashSet<string> { "perfil" },
                    new Unity.Services.CloudSave.Models.Data.Player.LoadOptions(
                        new Unity.Services.CloudSave.Models.Data.Player.ProtectedReadAccessClassOptions()));

                if (!datos.TryGetValue("perfil", out var item))
                    return new PerfilProgresion { nivel = 1, experiencia = 0 };

                var obj = Newtonsoft.Json.Linq.JObject.Parse(item.Value.GetAsString());
                return new PerfilProgresion
                {
                    nivel = (int?)obj["nivel"] ?? 1,
                    experiencia = (int?)obj["experiencia"] ?? 0
                };
            }
            catch (CloudSaveException ex)
            {
                Debug.LogError($"[ProgresionCliente] Error al leer el perfil ({ex.Reason}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[ProgresionCliente] Error de conexión al leer el perfil ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        /// <summary>Lee la lista de nodos de talento ya desbloqueados (Protected `progreso.desbloqueos`).</summary>
        public async Task<List<string>> LeerDesbloqueosAsync()
        {
            var lista = new List<string>();
            try
            {
                var datos = await CloudSaveSdk.Instance.Data.Player.LoadAsync(
                    new HashSet<string> { "progreso" },
                    new Unity.Services.CloudSave.Models.Data.Player.LoadOptions(
                        new Unity.Services.CloudSave.Models.Data.Player.ProtectedReadAccessClassOptions()));

                if (datos.TryGetValue("progreso", out var item))
                {
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(item.Value.GetAsString());
                    if (obj["desbloqueos"] is Newtonsoft.Json.Linq.JArray arr)
                        foreach (var t in arr) lista.Add((string?)t ?? string.Empty);
                }
            }
            catch (CloudSaveException ex)
            {
                Debug.LogError($"[ProgresionCliente] Error al leer desbloqueos ({ex.Reason}): {ex.Message}");
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[ProgresionCliente] Error de conexión al leer desbloqueos ({ex.ErrorCode}): {ex.Message}");
            }
            return lista;
        }

        private static ResultadoNodo InterpretarNodo(Newtonsoft.Json.Linq.JObject json)
        {
            if (json == null) return null;

            var resultado = new ResultadoNodo
            {
                success = (bool?)json["success"] ?? false,
                code = (string?)json["code"] ?? string.Empty,
                idNodo = (string?)json["idNodo"],
                costoMoneda = (string?)json["costoMoneda"],
                costoCantidad = (int?)json["costoCantidad"] ?? 0,
                saldoRestante = (int?)json["saldoRestante"] ?? 0
            };

            if (json["desbloqueos"] is Newtonsoft.Json.Linq.JArray arr)
                foreach (var t in arr) resultado.desbloqueos.Add((string?)t ?? string.Empty);

            return resultado;
        }
    }

    /// <summary>Perfil de progresión del jugador (nivel de cuenta y experiencia actual).</summary>
    public sealed class PerfilProgresion
    {
        public int nivel;
        public int experiencia;
    }

    /// <summary>Respuesta de Tienda.DesbloquearNodo (interpretada a mano desde JSON).</summary>
    public sealed class ResultadoNodo
    {
        public bool success;
        public string code;
        public string idNodo;
        public string costoMoneda;
        public int costoCantidad;
        public int saldoRestante;
        public List<string> desbloqueos = new();
    }
}
