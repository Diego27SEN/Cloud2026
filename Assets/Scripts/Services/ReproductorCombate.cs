using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.CloudCode;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;

namespace Cloud2026.Services
{
    /// <summary>
    /// Reproductor de combates autoritativos en el cliente.
    ///
    /// El servidor decide TODO: la semilla, el resultado y la recompensa. Este componente
    /// sólo:
    ///   1. Pide a Cloud Code (Tienda.ResolverCombate) que resuelva un combate,
    ///   2. reproduce el battle log devuelto por el servidor cada 0.6 s mediante eventos,
    ///   3. verifica la determinismo con Tienda.RepetirCombate (MismoBattleLog).
    ///
    /// No calcula daño, ni resultado, ni recompensa. Si el servidor no responde, no hay combate.
    /// </summary>
    public sealed class ReproductorCombate : MonoBehaviour
    {
        public const string Modulo = "Tienda";
        private const string FuncionResolver = "ResolverCombate";
        private const string FuncionRepetir = "RepetirCombate";

        [Tooltip("Segundos entre cada acción del battle log durante la reproducción visual.")]
        [SerializeField] private float segundosPorAccion = 0.6f;

        /// <summary>Se dispara por cada acción del battle log cuando se reproduce.</summary>
        public event Action<AccionCombate> AccionReproducida;

        /// <summary>Se dispara al terminar de reproducir todo el battle log.</summary>
        public event Action<ResultadoCombate> CombateTerminado;

        /// <summary>Último resultado resuelto por el servidor (null si no hay combate).</summary>
        public ResultadoCombate UltimoResultado { get; private set; }

        /// <summary>Id de la última operación de combate resuelta (para idempotencia/repetición).</summary>
        public string idOperacion { get; private set; }

        public bool EstaReproduciendo { get; private set; }

        /// <summary>
        /// Genera un id de operación nuevo y único. El servidor usa este id para garantizar la
        /// idempotencia del combate: repetir el mismo id NO vuelve a otorgar recompensa.
        /// </summary>
        public string NuevaOperacion()
        {
            idOperacion = Guid.NewGuid().ToString("N");
            return idOperacion;
        }

        /// <summary>
        /// Resuelve un combate en el servidor y devuelve el resultado. NO lo reproduce;
        /// para eso usa <see cref="ResolverYReproducirAsync"/>.
        /// </summary>
        public async Task<ResultadoCombate> ResolverAsync(string idOperacion, string[] heroes, string rivalId)
        {
            var args = new Dictionary<string, object>
            {
                ["idOperacion"] = idOperacion,
                ["heroes"] = heroes ?? Array.Empty<string>(),
                ["rivalId"] = rivalId
            };

            var resp = await CloudCodeSdk.Instance.CallModuleEndpointAsync<ResultadoCombate>(
                Modulo, FuncionResolver, args);
            return resp;
        }

        /// <summary>
        /// Repite un combate ya resuelto y comprueba que el battle log es idéntico.
        /// </summary>
        public async Task<ResultadoCombate> RepetirAsync(string idOperacion)
        {
            var resp = await CloudCodeSdk.Instance.CallModuleEndpointAsync<ResultadoCombate>(
                Modulo, FuncionRepetir, new Dictionary<string, object> { ["idOperacion"] = idOperacion });
            return resp;
        }

        /// <summary>
        /// Resuelve un combate y, si es válido, reproduce su battle log por eventos.
        /// Devuelve el resultado del servidor cuando la reproducción termina.
        /// </summary>
        public async Task<ResultadoCombate> ResolverYReproducirAsync(string idOperacion, string[] heroes, string rivalId)
        {
            var resultado = await ResolverAsync(idOperacion, heroes, rivalId);
            if (resultado == null || resultado.battleLog == null)
                return resultado;

            await ReproducirAsync(resultado);
            return resultado;
        }

        /// <summary>
        /// Enfrenta al jugador contra un rival real (NPC o playerId PvP) y reproduce el combate.
        /// Es la operación de combate de cara al jugador (Lab 09): el servidor decide todo;
        /// el cliente solo pide y muestra el resultado.
        /// </summary>
        public Task<ResultadoCombate> PelearAsync(string idOperacion, string[] heroes, string rivalId) =>
            ResolverYReproducirAsync(idOperacion, heroes, rivalId);

        /// <summary>
        /// Reproduce el battle log del resultado por eventos (secuencia visual).</summary>
        public IEnumerator ReproducirCoroutine(ResultadoCombate resultado)
        {
            if (resultado?.battleLog == null) yield break;

            EstaReproduciendo = true;
            foreach (var accion in resultado.battleLog)
            {
                AccionReproducida?.Invoke(accion);
                yield return new WaitForSeconds(segundosPorAccion);
            }
            EstaReproduciendo = false;
            CombateTerminado?.Invoke(resultado);
        }

        public async Task ReproducirAsync(ResultadoCombate resultado)
        {
            if (resultado?.battleLog == null) return;

            EstaReproduciendo = true;
            foreach (var accion in resultado.battleLog)
            {
                AccionReproducida?.Invoke(accion);
                await Task.Delay(TimeSpan.FromSeconds(segundosPorAccion));
            }
            EstaReproduciendo = false;
            CombateTerminado?.Invoke(resultado);
        }
    }

    /// <summary>Una acción del battle log devuelta por el servidor.</summary>
    [Serializable]
    public sealed class AccionCombate
    {
        public int turno;
        public string atacante;
        public string defensor;
        public int dano;
        public int vidaDefensor;
    }

    /// <summary>Respuesta de Tienda.ResolverCombate / RepetirCombate.</summary>
    [Serializable]
    public sealed class ResultadoCombate
    {
        public bool success;
        public string code;
        public bool repetida;
        public bool mismoBattleLog;
        public string idOperacion;
        public bool victoria;
        public AccionCombate[] battleLog;
        // `recompensa`, `saldos`, `progreso` son objetos polimórficos: se reciben como
        // JToken para que Newtonsoft no falle al deserializar según el flujo.
        public Newtonsoft.Json.Linq.JToken recompensa;
        public Newtonsoft.Json.Linq.JToken saldos;
        public Newtonsoft.Json.Linq.JToken progreso;
        // `perfil` (nivel/experiencia de cuenta) también es polimórfico: se recibe como JToken.
        public Newtonsoft.Json.Linq.JToken perfil;

        // Total de trofeos persistido tras el combate y puesto (1-based) que ocupó en la tabla.
        public int trofeos;
        public int puestoEnRanking;

        // Absorbe campos extra del servidor (p. ej. `detalle` en los rechazos) para que la
        // deserialización no falle aunque el DTO no los declare explícitamente.
        [Newtonsoft.Json.JsonExtensionData]
        private System.Collections.Generic.IDictionary<string, Newtonsoft.Json.Linq.JToken> _extra;
    }
}
