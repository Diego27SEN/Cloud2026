using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.Core;
using Unity.Services.CloudCode;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;

namespace Cloud2026.Services
{
    /// <summary>
    /// Cliente de LiveOps (Lab 12). TODO lo que afecta al valor del juego (factor de daño,
    /// descuento de tienda, héroes especiales, botín exclusivo y bonus de bienvenida) lo decide
    /// el servidor leyendo Remote Config y el estado Protected del jugador. Este cliente sólo
    /// PIDE la vista del evento y MUESTRA lo que el servidor devuelve; nunca calcula precios,
    /// bonos ni multiplicadores.
    ///
    /// Siguiendo el patrón de <see cref="RivalesCliente"/> / <see cref="RankingCliente"/>, la
    /// respuesta se lee como JObject para no romper si el servidor añade campos.
    /// </summary>
    public sealed class EventoLiveOps
    {
        public const string Modulo = "Tienda";
        private const string FuncionVista = "VistaEvento";
        private const string FuncionReclamar = "ReclamarBonusBienvenida";

        /// <summary>
        /// Pide al servidor la vista autoritativa del evento para el jugador actual. Devuelve
        /// null si la llamada falla.
        /// </summary>
        public async Task<VistaEvento> VistaAsync()
        {
            try
            {
                var json = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, FuncionVista, new Dictionary<string, object>());
                return Interpretar(json);
            }
            catch (CloudCodeException ex)
            {
                Debug.LogError($"[EventoLiveOps] Error de Cloud Code al leer el evento ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[EventoLiveOps] Error de conexión al leer el evento ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Pide al servidor reclamar el bonus de bienvenida. El servidor valida el segmento y el
        /// flag de "ya reclamado" contra el estado Protected real antes de acreditar saldo.
        /// </summary>
        public async Task<ResultadoBonus> ReclamarBonusBienvenidaAsync()
        {
            try
            {
                var json = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, FuncionReclamar, new Dictionary<string, object>());
                if (json == null) return null;

                return new ResultadoBonus
                {
                    success = (bool?)json["success"] ?? false,
                    code = (string?)json["code"] ?? string.Empty,
                    moneda = (string?)json["moneda"],
                    cantidad = (int?)json["cantidad"] ?? 0,
                    saldoNuevo = (int?)json["saldoNuevo"] ?? 0
                };
            }
            catch (CloudCodeException ex)
            {
                Debug.LogError($"[EventoLiveOps] Error de Cloud Code al reclamar bonus ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
            catch (RequestFailedException ex)
            {
                Debug.LogError($"[EventoLiveOps] Error de conexión al reclamar bonus ({ex.ErrorCode}): {ex.Message}");
                return null;
            }
        }

        private static VistaEvento Interpretar(Newtonsoft.Json.Linq.JObject json)
        {
            if (json == null) return null;

            var vista = new VistaEvento
            {
                success = (bool?)json["success"] ?? false,
                code = (string?)json["code"] ?? string.Empty,
                esNuevo = (bool?)json["esNuevo"] ?? false,
                nivelCuenta = (int?)json["nivelCuenta"] ?? 1,
                horaServidorUtc = (string?)json["horaServidorUtc"],
                activo = (bool?)json["activo"] ?? false,
                id = (string?)json["id"],
                nombre = (string?)json["nombre"],
                inicioUtc = (string?)json["inicioUtc"],
                finUtc = (string?)json["finUtc"],
                multiplicadorDano = (double?)json["multiplicadorDano"] ?? 1.0,
                descuentoTienda = (double?)json["descuentoTienda"] ?? 0.0,
                segundosRestantes = (long?)json["segundosRestantes"] ?? 0
            };

            if (json["heroesEspeciales"] is Newtonsoft.Json.Linq.JArray heroes)
                foreach (var h in heroes) vista.heroesEspeciales.Add((string?)h ?? string.Empty);

            if (json["bonusBienvenida"] is Newtonsoft.Json.Linq.JObject bonus)
            {
                vista.bonusDisponible = (bool?)bonus["disponible"] ?? false;
                vista.bonusMoneda = (string?)bonus["moneda"];
                vista.bonusCantidad = (int?)bonus["cantidad"] ?? 0;
            }

            return vista;
        }
    }

    /// <summary>Vista autoritativa del evento devuelta por Tienda.VistaEvento.</summary>
    public sealed class VistaEvento
    {
        public bool success;
        public string code;
        public bool esNuevo;
        public int nivelCuenta;
        public string horaServidorUtc;
        public bool activo;
        public string id;
        public string nombre;
        public string inicioUtc;
        public string finUtc;
        public double multiplicadorDano;
        public double descuentoTienda;
        public List<string> heroesEspeciales = new();
        public long segundosRestantes;
        public bool bonusDisponible;
        public string bonusMoneda;
        public int bonusCantidad;
    }

    /// <summary>Resultado de Tienda.ReclamarBonusBienvenida.</summary>
    public sealed class ResultadoBonus
    {
        public bool success;
        public string code;
        public string moneda;
        public int cantidad;
        public int saldoNuevo;
    }
}
