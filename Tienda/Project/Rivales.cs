using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Core;
using Unity.Services.CloudSave.Model;

namespace Tienda;

/// <summary>
/// Emparejamiento PvP: busca un rival real entre los jugadores que publicaron su nivel en el
/// índice público ordenado "nivel". Empieza con una franja estrecha (±2) y la amplía hasta
/// ±<see cref="FranjaMaxima"/> hasta reunir <see cref="CandidatosSuficientes"/> candidatos
/// (excluyendo al propio jugador). Todo se resuelve con el token de servicio: el cliente no
/// elige a su rival ni puede falsear su nivel.
/// </summary>
public sealed class Rivales
{
    private const int FranjaMaxima = 10;
    private const int PasoFranja = 2;
    private const int CandidatosSuficientes = 2;
    private const int LimiteConsulta = 25;

    /// <summary>Número de consultas que se harán como máximo antes de rendirse (franjas 2,4,...,10).</summary>
    public static int ConsultasMaximas => FranjaMaxima / PasoFranja;

    /// <summary>Límites [min, max] de la franja de nivel para una llamada al índice.</summary>
    public static (int Min, int Max) VentanaFranja(int nivel, int franja) => (nivel - franja, nivel + franja);

    /// <summary>Límites de la ventana más amplia posible (±<see cref="FranjaMaxima"/>).</summary>
    public static (int Min, int Max) VentanaMaxima(int nivel) => (nivel - FranjaMaxima, nivel + FranjaMaxima);

    /// <summary>Candidato leído del índice público (id de jugador + datos públicos).</summary>
    public sealed class Candidato
    {
        public string Id { get; set; } = string.Empty;
        public int Nivel { get; set; }
        public int Defensa { get; set; }
    }

    [CloudCodeFunction("BuscarRival")]
    public async Task<object> BuscarRival(IExecutionContext context, IGameApiClient api)
    {
        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return new { success = false, code = "sesion_requerida" };

        // Nivel del solicitante desde su propia llave pública "nivel". Si no publicó defensa/nivel,
        // no tiene sentido emparejarlo.
        var propios = await api.CloudSaveData.GetPublicItemsAsync(
            context, context.ServiceToken, context.ProjectId, playerId,
            new List<string> { "nivel", "defensa" });
        var propioMap = (propios.Data?.Results ?? new List<Item>())
            .ToDictionary(x => x.Key, StringComparer.Ordinal);

        if (!propioMap.ContainsKey("nivel") || !propioMap.ContainsKey("defensa"))
        {
            return new
            {
                success = true,
                code = "sin_defensa_publica",
                hubo = false,
                franja = 0,
                candidatos = 0,
                consultas = 0,
                lecturasConsumidas = 0,
                rival = (object?)null,
                mensaje = "Publica tu defensa y nivel antes de buscar rival."
            };
        }

        var nivel = LeerEntero(propioMap["nivel"].Value);

        var consultas = 0;
        var lecturas = 0;
        var franjaUsada = 0;
        var candidatos = new List<Candidato>();

        for (var franja = PasoFranja; franja <= FranjaMaxima; franja += PasoFranja)
        {
            franjaUsada = franja;

            var body = new QueryIndexBody(
                fields: new List<FieldFilter>
                {
                    new("nivel", nivel - franja, FieldFilter.OpEnum.GE),
                    new("nivel", nivel + franja, FieldFilter.OpEnum.LE)
                },
                returnKeys: new List<string> { "defensa", "nivel" },
                offset: 0,
                limit: LimiteConsulta,
                sampleSize: LimiteConsulta);
            consultas++;
            var respuesta = await api.CloudSaveData.QueryPublicPlayerDataAsync(
                context, context.ServiceToken, context.ProjectId, body, CancellationToken.None);

            var resultados = respuesta.Data?.Results ?? new List<QueryIndexResponseResultsInner>();
            lecturas += resultados.Count;

            candidatos = resultados.Select(ParseCandidato).Where(c => c != null).Select(c => c!).ToList();
            // Excluir al propio jugador (su entrada también aparece en el índice).
            candidatos.RemoveAll(c => c.Id == playerId);

            if (candidatos.Count >= CandidatosSuficientes)
                break;
        }

        if (candidatos.Count == 0)
        {
            return new
            {
                success = true,
                code = "sin_rivales",
                hubo = false,
                franja = franjaUsada,
                candidatos = 0,
                consultas,
                lecturasConsumidas = lecturas,
                rival = (object?)null,
                mensaje = $"No hay rivales entre los niveles {nivel - FranjaMaxima} y {nivel + FranjaMaxima}."
            };
        }

        var elegido = candidatos[Random.Shared.Next(candidatos.Count)];

        return new
        {
            success = true,
            code = "rival_encontrado",
            hubo = true,
            franja = franjaUsada,
            candidatos = candidatos.Count,
            consultas,
            lecturasConsumidas = lecturas,
            rival = new { id = elegido.Id, nivel = elegido.Nivel, defensa = elegido.Defensa }
        };
    }

    private static Candidato? ParseCandidato(QueryIndexResponseResultsInner fila)
    {
        // La identidad del jugador puede llegar como string o como objeto; se normaliza a string.
        var id = fila.Id?.ActualInstance?.ToString();
        if (string.IsNullOrEmpty(id)) return null;

        var datos = (fila.Data ?? new List<Item>()).ToDictionary(x => x.Key, StringComparer.Ordinal);
        var nivel = datos.TryGetValue("nivel", out var n) ? LeerEntero(n.Value) : 0;
        var defensa = datos.TryGetValue("defensa", out var d) ? LeerEntero(d.Value) : 0;
        return new Candidato { Id = id, Nivel = nivel, Defensa = defensa };
    }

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
}
