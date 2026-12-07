Implementa y verifica en vivo el Laboratorio 09 (Sistemas de Consulta de Rivales y Datos Públicos) partiendo de nuestro proyecto actual del Lab 08, siguiendo exactamente la guía GLAB-S09:

1. Preparación de escena:
   - En Assets/Scenes/MainFlow.unity, desactiva Lab08Pruebas (ejecutarPruebasReales = false o deshabilita el componente) para que no interfiera con las pruebas del Lab 09.

2. Índice público y configuración de recompensa PvP (CLI + Remote Config):
   - Crea el archivo de índice público S09-indice-nivel.json (en Assets/UGS/CloudSave/ o raíz del proyecto) para indexar la llave pública entera "nivel" (Id: "nivel_1", AccessClass: "public", EntityType: "player") y despliégalo con:
     ugs cloud-save data index player create --visibility public --body S09-indice-nivel.json
     Verifica con `ugs cloud-save data index list` que quede en status READY.
   - Actualiza Assets/UGS/RemoteConfig/S08-rivales-npc.rc agregando la entrada "pvp" (recompensa_moneda: "ORO", recompensa_cantidad: 200, trofeos: 10) y despliégalo en `production` con `ugs deploy`.

3. Backend Cloud Code en Tienda/Project/:
   - Crea Tienda/Project/Rivales.cs con la función `[CloudCodeFunction("BuscarRival")]`:
     * Lee el nivel del solicitante desde su llave pública "nivel" (si no publicó defensa, devuelve Hubo=false).
     * Amplía la franja progresivamente desde ±2 hasta FranjaMaxima=10 en pasos de 2 (`for (var franja = 2; franja <= 10; franja += 2)`), deteniéndose cuando haya al menos `CandidatosSuficientes = 2` tras excluir al propio jugador (`candidatos.RemoveAll(c => c.id == playerId)`).
     * Consulta el índice público usando `QueryIndexBody` con `FieldFilter.OpEnum.GE` (nivel - franja) y `FieldFilter.OpEnum.LE` (nivel + franja), `returnKeys = ["defensa", "nivel"]` y `_api.CloudSaveData.QueryPublicPlayerDataAsync(...)`.
     * Registra y devuelve en el resultado: `Hubo`, `Rival` (elegido al azar entre candidatos), `Franja`, `Candidatos`, `Consultas` (llamadas al servicio) y `LecturasConsumidas` (total de entradas devueltas incluyendo la propia).
   - Actualiza Tienda/Project/Combate.cs en `ResolverCombate(equipo, idRival)` para soportar PvP contra un `playerId` real:
     * Rechaza si `idRival == playerId` ("No puedes pelear contra tu propia defensa.").
     * Si `idRival` no está en `rivales_npc`, lee la llave pública `"defensa"` del `idRival`. Si no existe, rechaza ("No hay ningún rival..."). Si `defensa.Equipo.Count == 0`, rechaza ("tiene la defensa vacía: no se puede atacar.").
     * Lee el inventario `Protected` real del `idRival` y arma su equipo usando `tabla_heroes` de Remote Config (ignorando las stats que vengan en el JSON público). Si la defensa pública declara un héroe que el rival no posee en `Protected`, rechaza ("La defensa de «...» declara «...», que no está en su inventario.").
     * Si el atacante gana, otorga la recompensa de `pvp` (+200 ORO y +10 trofeos).
   - Agrega pruebas unitarias en Tienda/TestProject/UnitTest.cs para la lógica nueva, ejecuta `dotnet build` y `dotnet test`, y despliega el módulo con `ugs deploy Tienda.sln` verificando los 6 endpoints con `ugs cloud-code modules get Tienda`.

4. Cliente Unity (Assets/Scripts/Services/):
   - Verifica o crea los modelos `DefensaPublica` y llaves `Llaves.Defensa = "defensa"` y `Llaves.Nivel = "nivel"`.
   - Crea `RivalesCliente.cs` con:
     * `PublicarDefensaAsync(nombre, equipo, nivel)` que guarda `"defensa"` y `"nivel"` en una sola llamada `CloudSaveService.Instance.Data.Player.SaveAsync(..., new SaveOptions(new PublicWriteAccessClassOptions()))`.
     * `LeerDefensaDeAsync(playerId)` usando `new LoadOptions(new PublicReadAccessClassOptions(playerId))`.
     * `BuscarRivalAsync()` llamando a `Tienda.BuscarRival`.
   - Crea `Lab09Pruebas.cs` (prefijo `[L09]` en todos los logs) y añádelo a `GameBootstrap` en `MainFlow.unity` para ejecutar automáticamente en Play Mode contra `production`:
     a) Crear/autenticar al menos 4 perfiles distintos mediante `SwitchProfile` + `SignInAnonymouslyAsync`: jugadores B (nivel 21, con HEROE_GUERRERO), C (nivel 28, con HEROE_GUERRERO), D (nivel 20, defensa vacía `equipo: []`) y A (nivel 20, con HEROE_GUERRERO), comprando su héroe si no lo tienen.
     b) Verificar desde A que puede leer la defensa pública de B, y demostrar que intentar escribir en la defensa pública de B (petición HTTP cruda con token de A) devuelve HTTP 403 (`not permitted to access this user's data`).
     c) Ejecutar `BuscarRival` desde A (nivel 20): verificar `Hubo=True`, que se excluyó a sí mismo, franja ±2, candidatos, consultas y lecturas, y enfrentar a A contra el rival real mediante `ReproductorCombate.PelearAsync`.
     d) Probar caso límite: A enfrenta a D (defensa vacía) -> rechazado sin escribir nada.
     e) Probar caso límite de franja máxima: A publica nivel 50 y llama a `BuscarRival` -> `Hubo=False`, franja ±10, 6 consultas, 5 lecturas ("No hay rivales entre los niveles 40 y 60.").
     f) Probar 2 trampas: (1) B publica defensa declarando `HEROE_COLOSO` sin tenerlo y A intenta atacarlo -> rechazado; (2) A intenta llamar a `ResolverCombate` contra su propio `playerId` -> rechazado.
     g) Restaurar el perfil original de A al finalizar y mostrar resumen de estado final.

5. Ejecuta `Lab09Pruebas` en Unity Play Mode contra `production` y muéstrame las salidas de CLI, tests y logs `[L09]` completos.