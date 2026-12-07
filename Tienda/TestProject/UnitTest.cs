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
