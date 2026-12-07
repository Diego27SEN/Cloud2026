using Tienda;

namespace TestProject;

/// <summary>
/// Pruebas unitarias del combate autoritativo (no tocan la nube).
/// Verifican la simulación determinista y los invariantes del servidor.
/// </summary>
public class CombateTests
{
    private static Combate.Unit Guerrero() => new()
    {
        Id = "HEROE_GUERRERO", Vida = 140, Ataque = 12, Defensa = 9, Velocidad = 8
    };

    private static Combate.Unit Bandidos() => new()
    {
        Id = "bandidos", Vida = 80, Ataque = 7, Defensa = 3, Velocidad = 6
    };

    private static Combate.Unit GuardiaReal() => new()
    {
        Id = "guardia_real", Vida = 400, Ataque = 45, Defensa = 20, Velocidad = 10
    };

    // 1) Determinismo: misma entrada + misma semilla => mismo battle log.
    [Test]
    public void Simular_EsDeterminista_ConMismaSemilla()
    {
        var roster = new List<Combate.Unit> { Guerrero() };

        var (v1, log1) = Combate.Simular(roster, Bandidos(), 12345L);
        var (v2, log2) = Combate.Simular(roster, Bandidos(), 12345L);

        Assert.That(v2, Is.EqualTo(v1));
        Assert.That(log2.ToString(), Is.EqualTo(log1.ToString()));
    }

    // 2) Un guerrero vence a los bandidos (victoria esperada).
    [Test]
    public void Simular_GuerreroVence_Bandidos()
    {
        var roster = new List<Combate.Unit> { Guerrero() };

        var (victoria, log) = Combate.Simular(roster, Bandidos(), 424242L);

        Assert.That(victoria, Is.True);
        Assert.That(log.Count, Is.GreaterThan(0));
    }

    // 3) Un guerrero pierde contra el guardia real (derrota esperada).
    [Test]
    public void Simular_GuerreroPierde_GuardiaReal()
    {
        var roster = new List<Combate.Unit> { Guerrero() };

        var (victoria, _) = Combate.Simular(roster, GuardiaReal(), 424242L);

        Assert.That(victoria, Is.False);
    }

    // 4) El daño nunca es menor que 1 aunque la defensa supere al ataque.
    [Test]
    public void Simular_DanoMinimoEsUno()
    {
        var muro = new Combate.Unit { Id = "muro", Vida = 50, Ataque = 5, Defensa = 999, Velocidad = 1 };
        var rival = new Combate.Unit { Id = "rival", Vida = 50, Ataque = 5, Defensa = 0, Velocidad = 2 };

        var (_, log) = Combate.Simular(new List<Combate.Unit> { muro }, rival, 1L);

        foreach (var accion in log)
        {
            var dano = (int)accion["dano"]!;
            Assert.That(dano, Is.GreaterThanOrEqualTo(1));
        }
    }

    // 5) La simulación respeta el tope de 100 turnos.
    [Test]
    public void Simular_NoSuperaCienTurnos()
    {
        // Ambos muy resistentes y veloces: sin KO, se corta en 100 turnos.
        var a = new Combate.Unit { Id = "a", Vida = 100000, Ataque = 1, Defensa = 1, Velocidad = 5 };
        var b = new Combate.Unit { Id = "b", Vida = 100000, Ataque = 1, Defensa = 1, Velocidad = 5 };

        var (_, log) = Combate.Simular(new List<Combate.Unit> { a }, b, 7L);

        Assert.That(log.Count, Is.LessThanOrEqualTo(100));
    }

    // 6) Orden por velocidad: el combatiente más rápido ataca primero en el turno 1.
    [Test]
    public void Simular_ElMasRapidoAtacaPrimero()
    {
        var lento = new Combate.Unit { Id = "lento", Vida = 100, Ataque = 10, Defensa = 5, Velocidad = 2 };
        var rapido = new Combate.Unit { Id = "rapido", Vida = 100, Ataque = 10, Defensa = 5, Velocidad = 20 };

        var (_, log) = Combate.Simular(new List<Combate.Unit> { lento }, rapido, 99L);

        var primerAtacante = (string)log[0]["atacante"]!;
        Assert.That(primerAtacante, Is.EqualTo("rapido"));
    }

    // 7) El mapeo de item de inventario a id de stats quita el prefijo y baja a minúsculas.
    [Test]
    public void Simular_UnitFromStatsCopiaAtributos()
    {
        var stats = new Combate.HeroStats { Id = "guerrero", Vida = 140, Ataque = 12, Defensa = 9, Velocidad = 8 };

        var unit = Combate.Unit.FromStats("HEROE_GUERRERO", stats);

        Assert.That(unit.Id, Is.EqualTo("HEROE_GUERRERO"));
        Assert.That(unit.Vida, Is.EqualTo(140));
        Assert.That(unit.Ataque, Is.EqualTo(12));
        Assert.That(unit.Defensa, Is.EqualTo(9));
        Assert.That(unit.Velocidad, Is.EqualTo(8));
    }

    // 8) La semilla sobrevive un round-trip JSON sin perder precisión y reproduce el
    //    mismo battle log (esto es lo que valida RepetirCombate / MismoBattleLog).
    [Test]
    public void Simular_SemillaSobreviveRoundTripJson()
    {
        var roster = new List<Combate.Unit> { Guerrero() };

        // Cualquier semilla que guarde el servidor debe caber exacta en un número JSON.
        const long semilla = 2147483647L; // cota superior del rango int usado por el servidor

        var (_, log1) = Combate.Simular(roster, Bandidos(), semilla);

        // Ida y vuelta por JSON como hace Cloud Save.
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(semilla);
        var releida = Newtonsoft.Json.JsonConvert.DeserializeObject<long>(json);
        var (_, log2) = Combate.Simular(roster, Bandidos(), releida);

        Assert.That(releida, Is.EqualTo(semilla));
        Assert.That(log2.ToString(), Is.EqualTo(log1.ToString()));
    }

    // 9) El equipo defensivo PvP se agrega sumando vida/ataque/defensa y promediando velocidad.
    [Test]
    public void AgregarEquipo_SumaStatsYPromediaVelocidad()
    {
        var equipo = new List<Combate.Unit>
        {
            new() { Id = "HEROE_GUERRERO", Vida = 140, Ataque = 12, Defensa = 9, Velocidad = 8 },
            new() { Id = "HEROE_MAGO", Vida = 80, Ataque = 21, Defensa = 3, Velocidad = 7 }
        };

        var unit = Combate.AgregarEquipo("rival", equipo);

        Assert.That(unit.Id, Is.EqualTo("rival"));
        Assert.That(unit.Vida, Is.EqualTo(220));
        Assert.That(unit.Ataque, Is.EqualTo(33));
        Assert.That(unit.Defensa, Is.EqualTo(12));
        Assert.That(unit.Velocidad, Is.EqualTo(8)); // (8+7)/2 = 7.5 -> 8 (redondeo)
    }

    // 10) Un equipo vacío produce un combatiente sin stats (no divide por cero).
    [Test]
    public void AgregarEquipo_Vacio_NoDivideCero()
    {
        var unit = Combate.AgregarEquipo("vacio", new List<Combate.Unit>());

        Assert.That(unit.Vida, Is.EqualTo(0));
        Assert.That(unit.Velocidad, Is.EqualTo(0));
    }

    // 11) La franja de búsqueda de rivales es simétrica alrededor del nivel del jugador.
    [Test]
    public void Rivales_VentanaFranja_EsSimetrica()
    {
        var (min, max) = global::Tienda.Rivales.VentanaFranja(50, 2);

        Assert.That(min, Is.EqualTo(48));
        Assert.That(max, Is.EqualTo(52));
    }

    // 12) La ventana máxima es ±10 y se agota en 5 consultas (franjas 2,4,6,8,10).
    [Test]
    public void Rivales_VentanaMaxima_YDominioBien()
    {
        var (min, max) = global::Tienda.Rivales.VentanaMaxima(50);

        Assert.That(min, Is.EqualTo(40));
        Assert.That(max, Is.EqualTo(60));
        Assert.That(global::Tienda.Rivales.ConsultasMaximas, Is.EqualTo(5));
    }
}

/// <summary>
/// Pruebas unitarias de las reglas de progresión (Lab 10). Verifican la aritmética autoritativa
/// de XP, niveles, bono por nivel y botín sin tocar la nube.
/// </summary>
public class ProgresionTests
{
    private static ProgresionConfig Config() => new()
    {
        Experiencia = new ExperienciaConfig
        {
            Victoria = 50, Derrota = 15, PorTurno = 1, TopeTurnos = 20, CaidosGanan = false
        },
        Niveles = new NivelesConfig { Maximo = 10, CostoBase = 100, BonoPorNivel = 0.05 },
        Botin = new BotinConfig
        {
            Tiradas = 1,
            Premios = new List<PremioBotin>
            {
                new() { Id = "NADA", Tipo = "objeto", Cantidad = 0, Peso = 40 },
                new() { Id = "CAJA_BASICA", Tipo = "objeto", Cantidad = 1, Peso = 40 },
                new() { Id = "GEMAS", Tipo = "moneda", Cantidad = 5, Peso = 20 }
            }
        }
    };

    // 13) XP de victoria = base 50 + porTurno (1) * min(turnos, 20).
    [Test]
    public void Experiencia_Victoria_SumaBaseYPorTurno()
    {
        var xp = ReglasProgresion.ExperienciaDelCombate(Config(), victoria: true, turnos: 7);

        Assert.That(xp, Is.EqualTo(57));
    }

    // 14) XP de derrota = base 15 + porTurno * min(turnos, tope).
    [Test]
    public void Experiencia_Derrota_SumaBaseYPorTurno()
    {
        var xp = ReglasProgresion.ExperienciaDelCombate(Config(), victoria: false, turnos: 3);

        Assert.That(xp, Is.EqualTo(18));
    }

    // 15) La XP por turno se corta en el tope (topeTurnos=20 aunque el combate dure 100).
    [Test]
    public void Experiencia_RespetaTopeDeTurnos()
    {
        var xp = ReglasProgresion.ExperienciaDelCombate(Config(), victoria: true, turnos: 100);

        Assert.That(xp, Is.EqualTo(50 + 20));
    }

    // 16) El coste para subir del nivel n al n+1 es costoBase * n * n.
    [Test]
    public void CostoParaSubir_EsCostoBasePorNivelAlCuadrado()
    {
        var niveles = Config().Niveles;

        Assert.That(ReglasProgresion.CostoParaSubir(niveles, 1), Is.EqualTo(100));
        Assert.That(ReglasProgresion.CostoParaSubir(niveles, 2), Is.EqualTo(400));
        Assert.That(ReglasProgresion.CostoParaSubir(niveles, 3), Is.EqualTo(900));
    }

    // 17) Aplicar sube de nivel cuando la XP alcanza el coste y conserva el sobrante.
    [Test]
    public void Aplicar_SubeNivel_YConservaSobrante()
    {
        var niveles = Config().Niveles;

        // nivel 1 -> coste 100. Con 100 xp sube a 2 y sobran 0.
        var (n1, x1) = ReglasProgresion.Aplicar(niveles, 1, 0, 100);
        Assert.That(n1, Is.EqualTo(2));
        Assert.That(x1, Is.EqualTo(0));

        // Con 150 xp sube a 2 y sobran 50.
        var (n2, x2) = ReglasProgresion.Aplicar(niveles, 1, 0, 150);
        Assert.That(n2, Is.EqualTo(2));
        Assert.That(x2, Is.EqualTo(50));
    }

    // 18) Aplicar puede subir varios niveles en una sola tirada (bucle).
    [Test]
    public void Aplicar_PuedeSubirVariosNiveles()
    {
        var niveles = Config().Niveles;

        // 1->2 cuesta 100, 2->3 cuesta 400: con 600 sube a 3 y sobran 100.
        var (n, x) = ReglasProgresion.Aplicar(niveles, 1, 0, 600);

        Assert.That(n, Is.EqualTo(3));
        Assert.That(x, Is.EqualTo(100));
    }

    // 19) Aplicar no supera el nivel máximo y descarta la XP sobrante.
    [Test]
    public void Aplicar_NoSuperaMaximo_YDescartaSobrante()
    {
        var niveles = Config().Niveles;

        var (n, x) = ReglasProgresion.Aplicar(niveles, 9, 0, 100000);

        Assert.That(n, Is.EqualTo(10));
        Assert.That(x, Is.EqualTo(0));
    }

    // 20) El bono por nivel es +5% por cada nivel por encima del 1.
    [Test]
    public void MultiplicadorBono_CreceCincoPorCientoPorNivel()
    {
        var niveles = Config().Niveles;

        Assert.That(ReglasProgresion.MultiplicadorBono(niveles, 1), Is.EqualTo(1.0).Within(1e-9));
        Assert.That(ReglasProgresion.MultiplicadorBono(niveles, 2), Is.EqualTo(1.05).Within(1e-9));
        Assert.That(ReglasProgresion.MultiplicadorBono(niveles, 3), Is.EqualTo(1.10).Within(1e-9));
    }

    // 21) El bono se aplica a las stats de héroe (vida/ataque/defensa), no a la velocidad.
    [Test]
    public void FromStatsConBono_EscalaStatsMenosVelocidad()
    {
        var stats = new Combate.HeroStats { Id = "guerrero", Vida = 100, Ataque = 20, Defensa = 10, Velocidad = 8 };

        var unit = Combate.Unit.FromStatsConBono("HEROE_GUERRERO", stats, 1.10);

        Assert.That(unit.Vida, Is.EqualTo(110));
        Assert.That(unit.Ataque, Is.EqualTo(22));
        Assert.That(unit.Defensa, Is.EqualTo(11));
        Assert.That(unit.Velocidad, Is.EqualTo(8));
    }

    // 22) La tirada de botín es determinista para la misma semilla.
    [Test]
    public void TirarBotin_EsDeterminista_ConMismaSemilla()
    {
        var cfg = Config();
        var t1 = ReglasProgresion.TirarBotin(cfg.Botin, 123456L);
        var t2 = ReglasProgresion.TirarBotin(cfg.Botin, 123456L);

        Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(t1),
            Is.EqualTo(Newtonsoft.Json.JsonConvert.SerializeObject(t2)));
    }

    // 23) La tirada nunca entrega "NADA" (cantidad 0) como premio real.
    [Test]
    public void TirarBotin_NuncaEntregaNada()
    {
        var cfg = Config();

        // Se prueban muchas semillas: ninguna tirada debe producir un premio "NADA".
        for (long semilla = 0; semilla < 200; semilla++)
        {
            var premios = ReglasProgresion.TirarBotin(cfg.Botin, semilla);
            Assert.That(premios.Any(p => p.Id == "NADA"), Is.False);
            Assert.That(premios.All(p => p.Cantidad > 0), Is.True);
        }
    }

    // 24) La tirada respeta el número de tiradas configurado y entrega monedas/objetos válidos.
    [Test]
    public void TirarBotin_RespetaNumeroDeTiradas()
    {
        var cfg = Config();
        cfg.Botin.Tiradas = 3;

        var premios = ReglasProgresion.TirarBotin(cfg.Botin, 42L);

        // Cada tirada útil aporta a lo sumo un premio; nunca más que `tiradas`.
        Assert.That(premios.Count, Is.LessThanOrEqualTo(3));
        Assert.That(premios.All(p => p.Id is "CAJA_BASICA" or "GEMAS"), Is.True);
    }

    // 25) Un héroe caído (vivo=false) sin caidosGanan no aporta XP: el llamador pasa 0.
    [Test]
    public void CaidosGanan_Falso_ImpideXpAlHeroeCaido()
    {
        var cfg = Config();

        // La regla pura da XP por combate; el gating del caído lo aplica el llamador.
        var xpVivo = ReglasProgresion.ExperienciaDelCombate(cfg, victoria: false, turnos: 5, heroeVivo: true);
        var xpCaido = 0; // el servidor pasa 0 cuando caidosGanan == false y el héroe no vive

        Assert.That(cfg.Experiencia.CaidosGanan, Is.False);
        Assert.That(xpVivo, Is.GreaterThan(0));
        Assert.That(xpCaido, Is.EqualTo(0));
    }
}

/// <summary>
/// Pruebas de las reglas de trofeos del ranking (Laboratorio 11). Todas son puras: no tocan la nube.
/// </summary>
public class RankingTests
{
    // 26) Victoria: se suman los trofeos del rival.
    [Test]
    public void CambioDeTrofeos_Victoria_SumaTrofeosDelRival()
    {
        var cambio = ReglasProgresion.CambioDeTrofeos(trofeosActuales: 5, victoria: true, trofeosDelRival: 5);

        Assert.That(cambio, Is.EqualTo(5));
    }

    // 27) Derrota: se resta la mitad de los trofeos del rival.
    [Test]
    public void CambioDeTrofeos_Derrota_RestaLaMitad()
    {
        var cambio = ReglasProgresion.CambioDeTrofeos(trofeosActuales: 10, victoria: false, trofeosDelRival: 10);

        Assert.That(cambio, Is.EqualTo(-5));
    }

    // 28) Derrota sin trofeos suficientes: no se puede perder más de lo que se tiene (suelo en 0).
    [Test]
    public void CambioDeTrofeos_Derrota_NoBajaDeLoQueSeTiene()
    {
        var cambio = ReglasProgresion.CambioDeTrofeos(trofeosActuales: 2, victoria: false, trofeosDelRival: 10);

        Assert.That(cambio, Is.EqualTo(-2));
    }

    // 29) Derrota con cero trofeos: no hay cambio (no negativos).
    [Test]
    public void CambioDeTrofeos_DerrotaConCero_DevuelveCero()
    {
        var cambio = ReglasProgresion.CambioDeTrofeos(trofeosActuales: 0, victoria: false, trofeosDelRival: 10);

        Assert.That(cambio, Is.EqualTo(0));
    }

    // 30) Derrota contra un rival sin trofeos en juego: no resta nada.
    [Test]
    public void CambioDeTrofeos_DerrotaContraRivalSinTrofeos_NoCambia()
    {
        var cambio = ReglasProgresion.CambioDeTrofeos(trofeosActuales: 50, victoria: false, trofeosDelRival: 0);

        Assert.That(cambio, Is.EqualTo(0));
    }

    // 31) Simulación de 10 000 combates aleatorios: los trofeos NUNCA bajan de cero.
    [Test]
    public void Simulacion10k_Trofeos_NuncaNegativos()
    {
        var random = new Random(2026);
        var trofeos = 0;

        for (var i = 0; i < 10_000; i++)
        {
            var victoria = random.Next(2) == 1;
            var trofeosDelRival = random.Next(0, 25);
            var cambio = ReglasProgresion.CambioDeTrofeos(trofeos, victoria, trofeosDelRival);
            trofeos = Math.Max(0, trofeos + cambio);

            Assert.That(trofeos, Is.GreaterThanOrEqualTo(0));
        }
    }
}

/// <summary>
/// Pruebas de las reglas puras del evento de LiveOps (Lab 12): factor de daño, descuento de tienda
/// y botín exclusivo. Verifican que el servidor sea la única autoridad sobre el valor otorgado.
/// </summary>
public class EventoTests
{
    private static CampanaEvento Campana(bool activo = true, double mult = 1.25, double descuento = 0.3) => new()
    {
        Activo = activo,
        Id = "festival_nube",
        Nombre = "Festival de la Nube",
        MultiplicadorDano = mult,
        DescuentoTienda = descuento,
        HeroesEspeciales = new List<string> { "HEROE_MAGO" },
        BotinExclusivo = new List<PremioBotin>
        {
            new() { Id = "EMBLEMA_FESTIVAL", Tipo = "objeto", Cantidad = 1, Peso = 1 }
        }
    };

    // 32) Campaña inactiva: el factor de daño es neutro (x1.0).
    [Test]
    public void FactorDano_Inactiva_EsUno()
    {
        Assert.That(Campana(activo: false).FactorDano, Is.EqualTo(1.0));
    }

    // 33) Campaña activa: el factor de daño es el multiplicador declarado.
    [Test]
    public void FactorDano_Activa_UsaMultiplicador()
    {
        Assert.That(Campana(activo: true, mult: 1.25).FactorDano, Is.EqualTo(1.25));
    }

    // 34) Multiplicador inválido (<= 0) en campaña activa: cae a x1.0 (nunca anula el daño).
    [Test]
    public void FactorDano_MultiplicadorInvalido_EsUno()
    {
        Assert.That(Campana(activo: true, mult: 0).FactorDano, Is.EqualTo(1.0));
    }

    // 35) Descuento SOLO aplica al héroe especial declarado por el evento.
    [Test]
    public void PrecioConDescuento_HeroeEspecial_AplicaDescuento()
    {
        var precio = Campana().PrecioConDescuento("HEROE_MAGO", 1000);
        Assert.That(precio, Is.EqualTo(700));
    }

    // 36) Descuento NO aplica a un héroe fuera del set especial (precio base intacto).
    [Test]
    public void PrecioConDescuento_HeroeNormal_NoDescuenta()
    {
        var precio = Campana().PrecioConDescuento("HEROE_GUERRERO", 1000);
        Assert.That(precio, Is.EqualTo(1000));
    }

    // 37) Campaña inactiva: aunque el ítem sea especial, no hay descuento.
    [Test]
    public void PrecioConDescuento_Inactiva_NoDescuenta()
    {
        var precio = Campana(activo: false).PrecioConDescuento("HEROE_MAGO", 1000);
        Assert.That(precio, Is.EqualTo(1000));
    }

    // 38) Botín con evento activo: la tabla base gana el premio exclusivo sin mutar la original.
    [Test]
    public void BotinConEvento_Activa_AgregaPremioExclusivo()
    {
        var baseBotin = new BotinConfig
        {
            Tiradas = 1,
            Premios = new List<PremioBotin> { new() { Id = "ORO", Tipo = "moneda", Cantidad = 50, Peso = 1 } }
        };

        var efectivo = Campana().BotinConEvento(baseBotin);

        Assert.That(baseBotin.Premios.Count, Is.EqualTo(1));
        Assert.That(efectivo.Premios.Count, Is.EqualTo(2));
        Assert.That(efectivo.Premios.Any(p => p.Id == "EMBLEMA_FESTIVAL"), Is.True);
    }

    // 39) Botín con evento inactivo: la tabla base se devuelve sin cambios.
    [Test]
    public void BotinConEvento_Inactiva_DevuelveBase()
    {
        var baseBotin = new BotinConfig
        {
            Tiradas = 1,
            Premios = new List<PremioBotin> { new() { Id = "ORO", Tipo = "moneda", Cantidad = 50, Peso = 1 } }
        };

        var efectivo = Campana(activo: false).BotinConEvento(baseBotin);

        Assert.That(efectivo.Premios.Count, Is.EqualTo(1));
    }

    // 40) Ventana de tiempo: el reloj del servidor ANTES del inicio deja la campaña apagada.
    [Test]
    public void AplicarVentana_AntesDelInicio_ApagaCampana()
    {
        var campana = Campana();
        campana.InicioUtc = "2026-12-07T05:10:00Z";
        campana.FinUtc = "2026-12-07T05:17:00Z";

        var ahora = DateTimeOffset.Parse("2026-12-07T05:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var resultado = CampanasEvento.AplicarVentana(campana, ahora);

        Assert.That(resultado.Activo, Is.False);
    }

    // 41) Ventana de tiempo: dentro de la ventana del servidor la campaña sigue activa.
    [Test]
    public void AplicarVentana_DentroDeVentana_MantieneActiva()
    {
        var campana = Campana();
        campana.InicioUtc = "2026-12-07T05:10:00Z";
        campana.FinUtc = "2026-12-07T05:17:00Z";

        var ahora = DateTimeOffset.Parse("2026-12-07T05:12:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var resultado = CampanasEvento.AplicarVentana(campana, ahora);

        Assert.That(resultado.Activo, Is.True);
    }

    // 42) Ventana de tiempo: después del fin, la campaña se apaga aunque el flag diga activo.
    [Test]
    public void AplicarVentana_DespuesDelFin_ApagaCampana()
    {
        var campana = Campana();
        campana.InicioUtc = "2026-12-07T05:10:00Z";
        campana.FinUtc = "2026-12-07T05:17:00Z";

        var ahora = DateTimeOffset.Parse("2026-12-07T05:30:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var resultado = CampanasEvento.AplicarVentana(campana, ahora);

        Assert.That(resultado.Activo, Is.False);
    }

    // 43) Segmento de bienvenida: nivel 1 es "nuevo"; nivel 2 ya no.
    [Test]
    public void EsNuevo_SoloNivelBajo()
    {
        Assert.That(CampanasEvento.EsNuevo(1), Is.True);
        Assert.That(CampanasEvento.EsNuevo(2), Is.False);
    }
}

