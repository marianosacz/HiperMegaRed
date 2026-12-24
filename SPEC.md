# HiperMegaRed: especificación

Programa de Windows 11 que le dice a alguien que no sabe de redes si su internet anda bien, dónde está el problema y qué hacer. Mide la velocidad, vigila la conexión, reinicia el módem y ofrece mejoras que se pueden deshacer.

Regla de oro: **no promete lo que no puede**. Ningún programa supera los megas contratados. No hay botón "turbo", ni trucos de registro, ni cambios sin explicar qué hacen.

## 1. Hechos comprobados

- El módem soportado es el Technicolor CGA2121 (DOCSIS 3.0).
- El CGA2121 informa sin clave, por UPnP (`POST /WANCommonInterfaceConfig` y `/WANIPConnection`, puerto 80), los bytes de toda la casa y el tiempo conectado. **Los sentidos vienen invertidos**: `TotalBytesSent` es lo que baja a la casa y `TotalBytesReceived` lo que sube. Son contadores de 32 bits con signo (restar módulo 2^32). El tráfico entre equipos de la casa suma en los dos.
- speed.cloudflare.com: 403 con `bytes` >= 100 MB; 429 con `Retry-After` de casi una hora tras unos cientos de MB.
- La velocidad de una línea puede variar mucho, incluso dentro de una misma medición: un solo número no alcanza para hablar de un tope.
- La pérdida de datos puede ir y venir, y estar más allá del módem. Por eso se mide por tramo y se mira una ventana de minutos.

## 2. Decisiones

| Tema | Decisión | Motivo |
|---|---|---|
| Interfaz | Estado en una frase + camino Compu, Módem, Proveedor, Internet + una acción recomendada. Cuatro secciones: Inicio, Monitoreo, Optimizar, Ajustes | Comparadas 13 aplicaciones: lo que falla en todas es dar números sin decir si están bien |
| Tecnología | WPF con tema Fluent, .NET 11, sin NuGet. WinForms solo para el ícono de la bandeja | Aspecto nativo sin dibujar controles; se verifica en PNG sin abrir ventanas |
| Memoria | Arranca en la bandeja; la ventana se crea al pedirla; render por software | 57 MB contra 157 MB |
| Reinicio | El del propio módem (`tch_devicerestart=0x00`), igual que un toque corto al botón Reset | El toque largo borra la configuración: el programa no puede ni nombrar esa ruta |
| Medición | Cloudflare | M-Lab publica la IP del usuario para siempre; fast.com y Ookla no permiten este uso; LibreSpeed no tiene servidores en Sudamérica |
| Administrador | Se elevan `powershell.exe` o `netsh.exe` de System32 para la acción puntual, nunca el propio programa | El ejecutable vive en una carpeta escribible: elevarlo sería un riesgo |
| Módem | Solo lectura y reinicio | En una compu conectada solo por Wi-Fi, un cambio de Wi-Fi mal hecho la deja afuera |

**Afuera de esta versión:** cambiar canal o claves del Wi-Fi, límite de subida por QoS (sin prueba de que funcione y puede alertar a un antivirus), autotuning restringido, BBR2 (rompe conexiones locales), DoH, MTU, IPv6, consumo en vivo por programa (pide administrador y no ve QUIC).

## 3. Archivos y contratos

Todo en el espacio de nombres `HiperMegaRed`, C# con `Nullable` e `ImplicitUsings` (sin los usings de WinForms ni Drawing). Los tipos compartidos están en `Model.cs`. Identificadores en inglés, textos y comentarios en español. Comentarios solo donde el porqué no es obvio, firmados `// MS: AAAA-MM-DD: `.

```
Model.cs        tipos compartidos, números y tiempos en palabras (`Format`) y carpeta de datos (`DataFolder`)
Net.cs          placa, Wi-Fi, pings, DNS, contadores, UPnP, programas que usan internet
SpeedTest.cs    medición de velocidad
Watch.cs        vigía: pasadas, cortes y diagnóstico
Store.cs        ajustes, clave del módem, historial, informe para el proveedor
Modem.cs        cliente del CGA2121 y seguimiento del reinicio
Tweaks.cs       mejoras: leer, aplicar, deshacer
App.cs          entrada, instancia única, cierre, registro de errores
Tray.cs         ícono, menú y avisos de la bandeja
App.xaml        recursos y tema
Hub.cs          estado y acciones que comparten la bandeja y la ventana; mediciones automáticas
Styles.xaml     estilos comunes
MainWindow.xaml(.cs)   marco, secciones y confirmación del reinicio; grupos de opciones (`Choices`) e iconos que el lector de pantalla saltea (`Glyph`)
HomePage, MonitorPage, TweaksPage, SettingsPage   .xaml(.cs), una por sección
Chart.cs        gráfico de línea, área o barras contra el tiempo
Uses.cs         "Para qué te alcanza": función pura
Tests/*.cs      pruebas: cada una es un método `T_...` de `static partial class SelfTest` (`HiperMegaRed.exe --selftest archivo.txt`); las de `ScreenTests.cs` arman las secciones de verdad, sin ventana
Tests/Render*.cs   `--render carpeta`: PNG de cada estado sin mostrar ventanas
install.ps1     instala y desinstala
```

```csharp
// Net.cs
sealed record Link(string Id, int Index, bool Wifi, IPAddress Gateway, double Mbps = 0);   // Mbps del enlace
sealed record WifiInfo(int Rssi, int MHz);
static class Net {
    static Link? Current();                                                  // placa con puerta de enlace IPv4; null = sin red
    static WifiInfo? Wifi(Link link);                                        // null si no hay dato
    static Task<double> Ping(IPAddress ip, int timeoutMs);                   // ms, o -1
    static Task<double> Tcp(IPAddress ip, int port, int timeoutMs);          // ms hasta conectar, o -1
    static Task<IPAddress?> IspHop();                                        // primer salto después del módem (TTL 2)
    static Task<double> Dns(IPAddress server, string host, int timeoutMs);   // ms, o -1
    static (long Down, long Up) Bytes(Link link);
    static Task<(uint Down, uint Up)?> HomeBytes(IPAddress gateway);         // ya con el sentido corregido
    static Task<TimeSpan?> ModemUptime(IPAddress gateway);
    static Task<IReadOnlyList<(string Program, double MegaBytes)>> TopPrograms(TimeSpan window);
    static bool CallMode { get; }  static bool SetCallMode(bool on);         // pausa los escaneos Wi-Fi
    static bool Metered();
}
// SpeedTest.cs
static class SpeedTest {
    static Task<SpeedResult> Run(bool light, bool auto, IProgress<SpeedProgress>? progress, CancellationToken ct, Uri? server = null);
}   // lanza SpeedBlockedException(DateTime Until) ante 429 o 403
// Watch.cs
static class Judge { static Diagnosis Diagnose(IReadOnlyList<Tick> recent, SpeedResult? last, Settings s, bool callMode, double minLoss = 3, bool cable = false);
    static double NetLoss(IReadOnlyList<Tick> recent);  static double NetDelay(IReadOnlyList<Tick> recent);
    static Rates Line(SpeedResult? last, Settings s);  static bool Full(Rates r, Rates line, bool pc = false);
    static Rates Outside(Rates r, Rates line, bool pc = false); }   // cuánto da la línea, si está llena y qué sale de la casa; pc = r es de esta compu
sealed class CutDetector { Outage? Open { get; }  Outage? Feed(Tick t, bool newNetwork = false); }    // devuelve el corte cuando termina
sealed class Watch : IDisposable {
    event Action<Tick>? Ticked;  event Action<Diagnosis>? Changed;  event Action<Outage, bool>? Cut;   // bool = terminó
    Diagnosis Now { get; }  IReadOnlyList<Tick> Recent { get; }  Link? Link { get; }  IPAddress? IspHop { get; }  bool NotHome { get; }
    bool Fast { get; set; }  bool ModemRestarting { get; set; }  void Start();
}
// Store.cs
sealed class Settings { /* ver §4.4 */ static Settings Load(); void Save(); }
static class ModemLogin { static (string User, string Password)? Load(); static void Save(string user, string password); static void Delete(); }
static class History { static void Add(SpeedResult r); static void Add(Outage o); static void Add(Minute m);
    static List<SpeedResult> Speeds(DateTime since); static List<Outage> Outages(DateTime since); static List<Minute> Minutes(DateTime since); static void Prune(); }
static class Report { static string Build(DateTime since, Settings s, ModemInfo? modem, Outage? open = null); }   // open: el corte en curso
// Modem.cs
sealed class ModemException(string message) : Exception(message);            // mensaje listo para mostrar
sealed class Modem(IPAddress gateway, string user, string password, int port = 80) : IDisposable {
    Task<ModemInfo> Read(CancellationToken ct);  Task<TimeSpan> SendRestart(CancellationToken ct, Stopwatch? asked = null); }   // asked: desde que se confirmó; devuelve cuándo salió
static class ModemRestart { static Task<RestartResult> Run(Modem modem, IPAddress gateway, IProgress<RestartStage>? progress, CancellationToken ct); }
static class Signal { static (Level Level, string Text) Judge(ModemInfo info); }   // señal del cable en palabras
// Tweaks.cs
static class Tweaks { static Task<IReadOnlyList<Tweak>> Read(CancellationToken ct); static Task<string> Apply(string id, CancellationToken ct); static Task<string> Undo(string id, CancellationToken ct); }
// Interfaz (el contrato completo está en Hub.cs y MainWindow.xaml.cs)
enum Page { Home, Monitor, Tweaks, Settings }
interface ISection { void Refresh(); void Opened(); }   // Refresh: redibuja desde el Hub; Opened: al entrar, pide lo que tarda
partial class MainWindow : Window { MainWindow(Hub hub); void Go(Page page); void AskRestart(); void AskPassword(string? why); void AskPlan(); void CopyReport(Button button); }
partial class HomePage, MonitorPage, TweaksPage, SettingsPage : UserControl, ISection { ctor(MainWindow window, Hub hub) }
static partial class Render { static int Run(string folder, string? only); static void Shot(...); }   // Tests/Render.cs; cada sección saca sus fotos en Tests/Render<Sección>.cs
```

## 4. Comportamiento

### 4.1 Red (`Net.cs`)
- La placa en uso es la que tiene puerta de enlace IPv4 y está activa; si hay varias, la de menor métrica. Una VPN sin puerta de enlace queda afuera sola.
- Wi-Fi con `WlanQueryInterface`, opcode 19 (`realtime_connection_quality`): no pide ubicación. La frecuencia viene en MHz aunque la documentación diga kHz; el ancho de banda viene en 0. No usar `netsh`, ni escaneos, ni `current_connection` (abren un aviso de permisos).
- `Ping`: una instancia por envío. `Tcp`: `Socket.ConnectAsync` medido con `Stopwatch`.
- `Dns`: consulta UDP armada a mano. `System.Net.DnsResolver` contesta desde la memoria de Windows: después del primer servidor, los demás "responden" en 0,3 ms.
- UPnP: rutas fijas del CGA2121; si no responden, `null` y la interfaz oculta esos datos.
- `TopPrograms`: `powershell.exe` oculto que llama a `GetAttributedNetworkUsageAsync` y devuelve JSON. Es consumo acumulado, no velocidad.
- `SetCallMode`: `WlanSetInterface(handle, ref guid, 3, 4, ref valor, 0)` (`media_streaming_mode`), sin administrador. El handle queda abierto mientras dure y se libera al salir.

### 4.2 Medición (`SpeedTest.cs`)
1. **Demora en reposo:** 15 sondas cada 150 ms a 1.1.1.1 (ICMP y TCP 443). Mediana, variación y pérdida.
2. **Bajada:** 4 conexiones HTTP/1.1, `__down?bytes=10000000` repetido, 5 s (liviana: 2,5 s); se descarta el primer segundo; tope 120 MB (liviana 45 MB).
3. **Subida:** 4 conexiones a `__up`, 6 s (liviana 3 s), se descarta 1,5 s. Lo que se cuenta tiene que ser lo que de verdad salió, no lo que quedó en los búferes: se valida contra un servidor local con velocidad conocida, con error menor al 10 %.
4. Durante 2 y 3, sondas cada 150 ms: demora con la línea cargada.
- 429 o 403: `SpeedBlockedException` con la hora de `Retry-After` (sin dato: 30 min). Quien llama guarda `Settings.SpeedBlockedUntil` y no vuelve a pedir antes. Sin cabeceras falsas.
- Cancelable en cualquier momento. Sin datos personales en los pedidos.
- Un hueco de más de un segundo entre dos vueltas quiere decir que la compu durmió: la medición se corta con aviso y no se guarda.

### 4.3 Vigía (`Watch.cs`)
- Una pasada cada 5 s; cada 2 s con la ventana visible (`Fast`) o mientras hay fallas. En paralelo: ping al módem, al primer salto del proveedor, a 1.1.1.1 y a 8.8.8.8, y conexión TCP a 9.9.9.9:443: tres empresas distintas, para que la caída de una no parezca una falla de la línea. Un destino que falla 5 pasadas seguidas mientras otro contesta no se cuenta. DNS cada 30 s contra el servidor configurado. Bytes de la casa: cada pasada si `Fast`, si no una vez por minuto.
- **Corte:** 3 pasadas seguidas y al menos 10 s sin módem o sin ninguno de los tres destinos de internet; empieza en la primera que falló. Termina con 2 buenas seguidas. Si entre dos pasadas hay un salto de tiempo mayor a 30 s (la notebook durmió) o cambia la red, se descarta la ventana; un corte ya confirmado se guarda hasta la última pasada vista, igual que al cerrar el programa, y se dice "al menos 5 minutos" (`AtLeast`), sin avisar que internet volvió. **De quién es:** manda lo que duró más. Si empezó sin módem (corte de luz, el enchufe), los primeros 5 minutos desde que el módem vuelve a contestar siguen siendo del módem, que se está conectando. Es de esta compu solo si al volver la red ya había internet. Si cambia mientras dura, se vuelve a avisar: el informe se copia justo ahí. Los de un reinicio pedido desde el programa se guardan con `Ours = true`, salvo que sigan un minuto después de terminado.
- **En otra red** (`NotHome`: hay una clave guardada y el módem de acá es otro) se mira igual, pero no se guarda nada, no se mide solo, no se nombra al proveedor ni al plan de la casa y no se ofrece reiniciar. Monitoreo muestra lo que pasa ahora, y el corte se va de la lista al terminar. Si es la casa con un módem nuevo, se sale con "Olvidar"; una clave rechazada también lo suelta.
- **Pérdida:** sobre los últimos 5 minutos, con 20 pasadas como mínimo. Una conexión TCP que tarda 250 ms más que la mediana cuenta como perdida (es un reintento). Varias pasadas seguidas sin nada valen una sola, un destino que nunca contesta no es una falla, y las pasadas con la línea llena se miran aparte.
- **Diagnóstico**, función pura, primera regla que se cumple:

| # | Condición | Estado, lugar | Título | Acción |
|---|---|---|---|---|
| 1 | Sin placa conectada | Cortada, Pc | No estás conectado a ninguna red | |
| 2 | 3 pasadas sin módem | Cortada, Modem | No llego al módem | |
| 3 | 3 pasadas con módem y sin internet, o sin módem si nunca contestó | Cortada, Isp | Se cortó internet | Reiniciar módem |
| 4 | Internet anda pero el DNS falló 2 veces seguidas | Lenta, Dns | Las páginas no abren bien | Optimizar |
| 5 | Pérdida >= 3 % a internet repartida en 5 pasadas o más, al menos 2 de los destinos que contestan con >= 2 %, y lo perdido hacia el módem no la explica | Lenta, Isp | Internet anda con problemas | Reiniciar módem; si ya se reinició en las últimas 24 h, copiar el informe |
| 6 | La misma pérdida, pero ya está entre la compu y el módem; o más de 30 ms al módem **y**, en esa misma pasada, 30 ms más que lo normal a internet, en 4 pasadas y el 5 % | Lenta, Wifi | El Wi-Fi anda flojo (o "El cable al módem anda flojo") | |
| 7 | La casa usa >= 80 % de la subida o >= 90 % de la bajada conocidas durante 30 s, y la demora sube >= 30 ms o se pierden datos. Conocida = última medición, más lo que la casa ya usaba; si no hay, o la hizo un Wi-Fi que no da para el plan, el plan | Lenta, Home | La línea está ocupada | |
| 8 | Sin la línea llena, internet tarda 150 ms o más (mediana de 5 minutos) | Lenta, Isp | Internet anda con problemas | Como la 5 |
| 9 | Última medición (24 h), más lo que la casa ya usaba, < 70 % del plan | Lenta, Isp | Te llega menos de lo que pagás | Copiar informe |
| | Lo mismo, pero medido por un Wi-Fi que no da para el 70 % del plan (0,6 x la velocidad del enlace) | Lenta, Wifi | El Wi-Fi no da para todo tu plan | |
| 10 | Nada de lo anterior | Bien | Tu internet anda bien | |

  Entre la 5 y la 6 se decide comparando la pérdida hacia el módem y hacia internet en los 15 minutos que guarda el vigía. Un problema aparece enseguida y se va cuando hace 2 minutos que no se ve (30 s en las reglas 4 y 7; los cortes, en el acto); el número del cartel se actualiza cada 30 s. Durante un reinicio pedido, un corte se muestra como "El módem se está reiniciando".

  Con menos de 5 pasadas, o ninguna buena, y sin corte: `Unknown`, "Mirando tu conexión…". Si recién empieza y ya se pierden datos, lo dice sin acusar a nadie, y ese aviso tampoco parpadea. Una línea sana (0,3 % de pérdida al azar) no puede dar falsas alarmas más de una vez por día, y el cartel no puede parpadear entre dos estados. La regla 7 dice si es esta compu (>= 60 % del tráfico) u otro equipo de la casa. `Detail` explica en una o dos frases, con el número y a quién descarta ("No es tu Wi-Fi ni esta compu").
- Lo que se pasan los equipos de la casa entre sí suma igual en las dos cuentas del módem: una "subida" de más de 1,5 veces la de la línea es eso, y se descuenta lo que está en las dos. En la cuenta de esta compu va en un solo sentido: ahí no se cuenta. Más chica no se distingue de una subida de verdad.
- Un `Minute` por minuto a `History`, solo con las pasadas en las que había red; varias seguidas sin nada valen una. Todo tolera cambios de red, suspensión y placa que desaparece; ninguna excepción mata el bucle.

### 4.4 Datos (`Store.cs`)
- Carpeta `%LOCALAPPDATA%\HiperMegaRed`. `ajustes.json`: `PlanDown`, `PlanUp` (0 = no se sabe), `ModemReady` (la clave ya funcionó una vez), `ModemMac` (en qué módem), `AutoTests` (0, 2 o 4 por día; 2 de fábrica), `NotifyCuts` (sí), `SpeedBlockedUntil`, `LastRestart`, `RestartSeconds`, `TrayNoticeShown`. Escritura atómica (archivo temporal y reemplazo). Archivo roto: valores de fábrica y copia `.roto`.
- **Usuario y clave del módem:** en el Administrador de credenciales de Windows (`CredWrite`, `HiperMegaRed/modem`, equipo local), nunca en un archivo ni en un registro. Los dos pueden ir vacíos.
- `mediciones.csv`, `cortes.csv`, `minutos.csv`: cultura invariable, hora local ISO. Cada medición lleva lo que la casa ya usaba (más de 5 megas en la última muestra) y la velocidad del Wi-Fi (0 = por cable). Una línea rota se saltea. `Prune` deja 30 días de minutos y 1 año del resto.
- `Report`: texto para mandarle al proveedor: período, pérdida por tramo (todos los minutos valen lo mismo; sin los cortes ni los minutos con la línea llena), cortes (sin los propios, con el que está en curso), mediciones contra el plan (las de un Wi-Fi que no da para el plan no cuentan en el promedio), tiempo encendido del módem, señal del cable y eventos T3 (R2.0, R5.0) y T4 (R4.0) si hay. Los datos del módem llevan la hora de lectura, y los de antes de un reinicio no van. Lo que no se sabe no se escribe. Sin IP, MAC, número de serie ni nombre de la red.

### 4.5 Módem (`Modem.cs`)
- **Lista blanca de rutas, y nada más.** GET `/st_gateway.html`, `/st_docsis.html`, `/st_docsis_event.html`, `/ad_restart_gateway.html`, `/logout.html`. POST `/goform/logon`, `/goform/ad_restart_gateway`. Cualquier otra lanza excepción antes de tocar la red; hay una prueba que lo verifica.
- Login: `username_login`, `password_login`, `language_selector=en`; sin seguir redirecciones. Correcto = cookie `sec` y `Location` distinta de `/logon.html`. Los dos campos pueden ir vacíos: así viene de fábrica. Una clave rechazada no se reintenta; si mientras tanto se guardó otra que anduvo, esa queda. La clave es de un solo módem: si la dirección física (`SendARP`) no es la de donde funcionó, no se manda; "Probar" adopta el que haya. Siempre `GET /logout.html` al terminar.
- HTTP plano, un pedido a la vez, límite de 15 s, `Connection: close`, nunca HEAD. HTML con `/goform/logon` = sesión vencida: un solo reingreso. Corte de conexión: un reintento y después "tu módem no informa este dato".
- Leer con los comentarios HTML quitados (traen copias viejas de las tablas), columnas por `data-i18n`, cultura invariable. Bajada en `th`, subida en `td`. De los eventos se guardan solo la fecha y el código: el texto trae direcciones MAC.
- **Reinicio:** leer `csrftoken` fresco y un solo `POST` con `csrftoken` y `tch_devicerestart=0x00`. Un corte después del envío no es éxito ni error: se verifica. Etapas: orden enviada, módem apagado (3 pings fallidos), módem prendido, internet de vuelta. Si en 2 minutos no se apagó: "No se reinició". Límite total 10 minutos. Al volver, haya internet o no, se confirma con el tiempo conectado; con internet se guarda la duración. **Si la compu se duerme en el medio**, no se guarda la duración, al despertar se mira enseguida el tiempo conectado, y antes de dar algo por perdido se esperan 2 minutos más. Si el módem o internet vuelven después del límite, Inicio lo dice. Pasados 2 minutos de la confirmación, la orden ya no sale.
- Señal del cable. Bajada: bien entre -8 y +11 dBmV con SNR >= 35; mal fuera de ±15 o SNR < 30 (33 si la potencia es menor a -6); lo demás, regular. Subida: bien 40-48; regular 35-40, menos de 35 o 48 hasta el tope; mal por encima del tope (57 con 1 canal, 54 con 2, 51 con 3 o más). Varios T4 (R4.0) o R7.0 en 24 h: regular o peor.

### 4.6 Mejoras (`Tweaks.cs`)
Cada una dice qué cambia, su estado y si se puede deshacer. **Antes de aplicar se guarda el valor anterior en `cambios.json`.** Después de aplicar se vuelve a leer: solo se dice "Aplicada" si quedó. Si no cambió nada, el valor guardado se descarta, salvo que el comando haya pasado su límite de 60 s: puede terminar después.

| Id | Qué | Lee | Aplica | Deshace |
|---|---|---|---|---|
| `dns` | Servidor DNS más rápido | Mediana de 6 sitios por servidor, 3 vueltas, sin contar la primera. Se ofrece solo si gana 20 ms y 30 % | `Set-DnsClientServerAddress` (admin) | Repone la lista guardada |
| `energia` | Ahorro de energía del Wi-Fi | `powercfg` (0 = máximo rendimiento) | `powercfg` | Valor guardado |
| `recepcion` | Ajuste de recepción de Windows (autotuning) | `Get-NetTCPSetting` | `netsh ... normal` (admin) | Valor guardado |
| `wifi` | Señal y banda | `Net.Wifi` | Solo informa y aconseja | |
| `entrega` | Compartir actualizaciones con otras PC | Modo de Optimización de entrega | Solo informa | |
| `reparar` | Reparar la conexión | | `ipconfig /flushdns` y `ipconfig /renew "<placa>"` | |

UAC cancelado (error 1223) = "No se aplicó ningún cambio". Nada de `-EncodedCommand` ni `-ExecutionPolicy Bypass`: los antivirus de empresa los marcan. Los argumentos elevados se arman solo con valores validados (`IPAddress`, enteros).

### 4.7 Aplicación (`App.cs`, `Hub.cs`)
`Hub` es lo que comparten la bandeja y la ventana; vive y avisa (`Changed`) en el hilo de la interfaz. El contrato es el propio `Hub.cs`. **Sin `Start()` no hace nada:** ninguna de sus operaciones toca la red, el módem ni la PC. Por eso `--render` puede armar cualquier estado escribiendo las propiedades.

Reglas del `Hub`:
- Una sola operación larga a la vez (medir, reiniciar, aplicar; `Busy`): si se pide otra, no hace nada y la interfaz ya la muestra deshabilitada.
- Reiniciar sin clave guardada no falla: la ventana lleva a Ajustes, al campo de la clave, con el motivo.
- Antes de reiniciar guarda `LossBefore` y `SpeedBefore`. Después de un reinicio con éxito mide solo, para mostrar si mejoró: antes y después, en la misma pantalla. No dice que sirvió antes de 100 pasadas ni si el diagnóstico sigue mal, y no compara megas si la casa estaba usando la línea.
- Con la ventana a la vista (`SetVisible`) el vigía mira cada 2 s; si no, cada 5.

Instancia única con `Mutex` `Local\HiperMegaRed-4c1d7e` y eventos `Local\HiperMegaRed-4c1d7e-show` y `Local\HiperMegaRed-4c1d7e-exit`. `--tray` arranca sin ventana. Ícono de bandeja con forma distinta por estado y el título del diagnóstico al pasar el mouse. Menú: Abrir, Medir velocidad, Modo llamada, Reiniciar módem…, Salir. Cerrar la ventana la deja en la bandeja (avisa la primera vez). Avisa cortes de más de 20 s y cuando vuelve, con la duración. Mediciones automáticas livianas en horarios variables, nunca con la línea ocupada, en otra red, en red de uso medido, en modo llamada ni con internet cortada. "Iniciar con Windows": apagado de fábrica (clave Run de HKCU, con `--tray`).

## 5. Interfaz

La frase con su motivo y su botón va arriba, y el camino, grande, justo debajo, con una línea que baja hasta el tramo que falla. Después, la última medición contra el plan y para qué alcanza.

Ventana con 980 x 680 de contenido, mínimo 900 x 600. Cada página va en un `ScrollViewer` y ningún texto tiene ancho o alto fijo: lo que no entra, baja de línea o se desplaza. Márgenes de 32 a los lados y 20 arriba y abajo, separaciones de 16 y 24. Iconos de Segoe Fluent Icons; el módem es un dibujo propio. Estilos comunes en `Styles.xaml` (`Title`, `Strong`, `Body`, `Caption`, `Icon`, `Mark`, `Card`, `Divider`, `WithIcon`, `SectionBar`, `Section`, `Options`, `Option`, `Switch`). El nombre del proveedor sale de `Settings.Provider`.

### 5.1 Inicio
- **Tarjeta de estado**, arriba y sin fondo de color: `Mark` de 44 px, título de 28 px, `Detail` y una línea con qué hacer; a la derecha, el botón de la acción recomendada en acento y, si hace falta, un enlace debajo. Si es reiniciar: "Te quedás sin internet unos 3 minutos." (con el tiempo aprendido, si ya lo hay). Si la culpa es del proveedor, el enlace es "Copiar informe para tu proveedor" (o el nombre cargado en Ajustes). Si internet anda bien: "No tenés que hacer nada." y "Reiniciar módem" en estilo neutro.
- **Camino:** cuatro puntos grandes con su nombre y qué son ("El aparato de tu casa", "Tu compañía de internet"). Un solo tramo resaltado, el que falla: grueso, partido, con `Mark` grande y "Acá está el problema"; una línea lo une con la tarjeta de estado. Los demás tramos van finos y neutros, con su dato debajo ("2 ms de demora"). Con `Spot.Isp`, el tramo es módem a proveedor si el primer salto pierde 2 % o más; si no, proveedor a internet. Lo que queda después de un corte se apaga, siempre con contraste de 3:1 o más.
- Un solo número de pérdida en toda la pantalla: el de `Detail`.
- **Última medición:** Bajada, Subida, Demora, en ese orden. Bajo la bajada, una barra y "60 % de tu plan de 300"; sin plan cargado, "Decime qué plan tenés" lleva a Ajustes. Subida: "Lo que mandás: fotos, tu cámara". Demora: "60 ms cuando la línea está ocupada". "Medido hoy a las 17:48" y, si la casa ya la usaba, "con 45 megas ya en uso".
- **Midiendo:** "Paso 2 de 3", número en vivo, barra, "Faltan unos 12 segundos. Mejor no uses internet mientras tanto." y Cancelar. Nada salta de lugar respecto del reposo.
- **Cortada:** "Medir velocidad" deshabilitado, "Vas a poder medir cuando vuelva internet" y la medición vieja marcada "antes del corte".
- **Para qué te alcanza:** Videollamadas, Películas en 4K, Juegos, cada una con signo, palabra y consecuencia ("La imagen se puede trabar"). Nunca contradice el estado: si internet anda bien, nada sale "Regular" por pérdida. La demora es la peor entre la medida y la de ahora.
- **Modo llamada o juego:** interruptor. "Evita cortecitos del Wi-Fi mientras está activo."

### 5.2 Reinicio
- Confirmación dentro de la ventana: "¿Reiniciar el módem?", "Se corta internet en toda la casa unos 3 minutos. No se borra ninguna configuración." Foco en Cancelar; Esc cancela.
- Avance en la tarjeta de estado, con reloj: Orden enviada, Módem apagado, Módem prendido, Internet de vuelta. Después mide solo y compara: "Antes se perdía el 9 %, ahora 0 %".
- Sin clave guardada: "Para reiniciarlo desde acá hace falta la clave del módem", con "Poner la clave", que abre Ajustes con el foco en el campo.
- "Reiniciar módem" está también en la barra superior de las otras tres secciones, en estilo neutro.

### 5.3 Monitoreo
- Encabezado en palabras ("2 cortes, el más largo de 3 minutos"; "No vi cortes en las últimas 24 horas", porque la compu pudo estar apagada) y segunda línea con lo que pasa ahora. A la derecha: En vivo, 24 horas, 7 días y "Copiar informe para tu proveedor". Si la señal del módem falta o tiene más de 5 minutos, primero la lee: el botón dice "Leyendo el módem…".
- **Cuánto internet se usa:** bajada y subida. Toda la casa como área con el color de acento, nunca por debajo de esta compu; esta compu como línea sin relleno. "Toda la casa" incluye lo que se pasan los equipos entre sí: se aclara al pasar el mouse por la leyenda.
- **Demora y cortes:** demora como línea, datos perdidos en su propia franja con escala, cortes como marcas que cruzan los dos gráficos con su duración.
- En vivo sale de `Watch.Recent`; 24 horas y 7 días, de `History.Minutes`, agrupados en 200 puntos como máximo; la pérdida de cada punto es el promedio de sus minutos, con el peor en tono claro. Los minutos con corte no entran en la pérdida: ya están marcados, y un 100 aplastaría la escala. Escalas con números redondos calculadas de los datos. Valor exacto al pasar el mouse. Hueco donde no hubo datos (PC apagada): nunca se une con una línea.
- Sin datos: "Todavía no hay historia. Empecé a mirar hace 5 minutos."
- **Cortes y mediciones:** separados en Hoy, Ayer y fecha, con el lugar de cada corte. **Qué programas usan internet:** de esta compu, últimas 24 horas, se carga al abrir la sección.

### 5.4 Optimizar
- Encabezado: "Esta compu ya está bien ajustada" o "Hay 1 cosa para mejorar". Filas agrupadas, estado en dos líneas ("Ya está bien", "Responde en 11 ms"). El color de acento se reserva para "Aplicar" cuando hay algo para mejorar. Con cambios: "Aplicada" y Deshacer.
- Señal del cable del módem: con clave, lo que dice `Signal.Judge`; sin clave, signo neutro, "Falta la clave" y "Ir a Ajustes".

### 5.5 Ajustes
- Plan: 40, 100, 300, 500, Otro (con campo numérico) y No sé. Usuario y clave del módem, con "Probar" y el resultado abajo; "Se guardan en el Administrador de credenciales de Windows". Mediciones automáticas: Nunca, 2 por día, 4 por día. Avisar los cortes. Iniciar con Windows. Los cambios se guardan solos.

### 5.6 Accesibilidad y claridad
- Todo se maneja con teclado, con foco visible también en las plantillas propias. Grupos de opciones: un solo Tab para entrar, por la elegida, y flechas para moverse y elegir, con nombre de grupo accesible (`Choices`). Orden de Tab igual al orden de lectura.
- Nombre accesible en cada control sin texto. Los gráficos tienen un `AutomationPeer` que devuelve el resumen en palabras. Los cambios de estado se anuncian: `LiveSetting` más `AutomationEvents.LiveRegionChanged` (solo el primero no anuncia nada).
- Contraste 4,5:1 en texto y 3:1 en signos, líneas y puntos apagados; en claro, oscuro y alto contraste. Nunca solo color: forma y palabra.
- Nada se corta con frases un 30 % más largas ni con el texto al 125 %. Sin anchos o altos fijos en lo que tiene texto. Los gráficos tienen `MinHeight`.
- Nada cambia de lugar al empezar o terminar una medición: el espacio de la barra está reservado.
- Palabras simples: "cuando se está usando mucho internet" y no "con la línea cargada"; "cortecitos" y no "microcortes"; "la banda rápida (5 GHz)"; el DNS es "lo que encuentra las páginas".
- El color de acento es para una sola cosa por pantalla: la acción que conviene. "Probar", "Poner la clave" y "Copiar informe" van en estilo neutro.
- Al actualizar no se reconstruye el control que tiene el foco.

## 6. Pruebas

- `--selftest`: diagnóstico regla por regla, cortes (parpadeo, suspensión, reinicio propio), archivos rotos, informe sin datos privados, lista blanca del módem, módem falso en 127.0.0.1 (login bueno y malo, sesión vencida, corte de conexión, reinicio completo y reinicio que no ocurre), velocidad contra un servidor local con límite conocido, 429.
- `--render carpeta`: PNG de todas las secciones y estados, claro y oscuro, sin mostrar ventanas.
- A mano: medición real, vigía real y consumo de memoria y procesador en la bandeja (objetivo: menos del 1 % de un núcleo).
- Las pruebas nunca reinician un módem de verdad ni usan su clave: eso lo pide la persona desde el programa.
