# HiperMegaRed

Programa de Windows 11 que le dice a alguien que no sabe de redes si su internet anda bien, dónde está el problema y qué hacer.

![Captura](docs/captura.png)

## Qué hace

- Muestra el estado en una frase y el camino compu, módem, proveedor, internet, con el tramo que falla.
- Mide bajada, subida y demora, y compara con el plan contratado.
- Vigila la conexión desde la bandeja, anota los cortes y avisa cuando se corta y cuando vuelve.
- Grafica el uso, la demora, los datos perdidos y los cortes (en vivo, 24 horas y 7 días).
- Arma un informe en texto para mandarle al proveedor.
- Ofrece algunas mejoras de Windows (DNS, ahorro de energía del Wi-Fi, ajuste de recepción) que se pueden deshacer.
- Con un módem Technicolor CGA2121, lo reinicia y lee la señal del cable.

El reinicio y la lectura de la señal funcionan solo con el Technicolor CGA2121. El resto anda con cualquier conexión. No promete más velocidad que la contratada.

## Cómo está hecho

C# sobre .NET 11, WPF con tema Fluent y sin paquetes NuGet. WinForms se usa solo para el ícono de la bandeja.

- **Lista blanca de rutas del módem.** El módem tiene páginas que borran la configuración o dejan la casa sin internet. El cliente que entra con la clave solo puede pedir siete combinaciones de método y ruta, y cualquier otra lanza una excepción antes de tocar la red. Aparte, y sin clave, se leen por UPnP el tráfico y el tiempo conectado.
- **Una sola conexión por pedido al módem.** Cuando el módem corta sin responder, .NET puede repetir el pedido por su cuenta. Con una única conexión eso no pasa, y la orden de reinicio no sale dos veces.
- **Diagnóstico como función pura.** Recibe las pasadas del vigía y no mira el reloj ni la red. Así las pruebas simulan horas de conexión sin esperar.
- **Consulta DNS armada a mano.** La API de .NET puede contestar desde la memoria de Windows, y acá hace falta saber si el servidor responde y cuánto tarda.
- **La subida se cuenta cuando el servidor contesta.** `HttpClient` da por enviado lo que quedó en los búferes. Contar eso daría una velocidad que no es.
- **Nunca se eleva el propio programa.** El ejecutable vive en una carpeta que el usuario puede escribir. Para lo que pide administrador se elevan herramientas de Windows desde `System32`, con la acción puntual.

El resto de las decisiones y el comportamiento completo están en [SPEC.md](SPEC.md).

## Instalar

Requisitos:

- Windows 11 de 64 bits (x64).
- SDK de .NET 11, con `dotnet` en el `PATH`.
- Windows PowerShell 5.1, que viene con Windows.

Desde una copia del repositorio:

```powershell
# Compilar
dotnet build -c Release

# Instalar o actualizar (compila y publica por su cuenta)
powershell -ExecutionPolicy Bypass -File .\install.ps1

# Desinstalar
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall
```

Se instala para el usuario actual, en `%LOCALAPPDATA%\Programs\HiperMegaRed`, con un acceso en el menú Inicio. No pide administrador.

Al desinstalar quedan el historial y los ajustes en `%LOCALAPPDATA%\HiperMegaRed`. Si hay mejoras aplicadas, el script se detiene para que se deshagan antes. Con `-Force` desinstala igual.

## Pruebas

```powershell
dotnet build -c Release
Start-Process -Wait .\bin\Release\net11.0-windows\HiperMegaRed.exe -ArgumentList '--selftest','resultado.txt'
Get-Content resultado.txt
```

Para correr solo algunas, se agrega una parte del nombre: `'--selftest','resultado.txt','Modem'`.

Cubren el diagnóstico regla por regla, los cortes, el historial y el informe, la lista blanca, el ingreso y el reinicio contra un módem de mentira en `127.0.0.1`, la medición contra un servidor local de velocidad conocida, las mejoras sobre una PC de mentira y las pantallas sin mostrar ventanas. No reinician un módem real ni cambian ajustes de Windows. Escriben y borran una credencial de prueba en el Administrador de credenciales, y la prueba del ciclo del vigía usa la red si la hay.

Las páginas de `Tests/modem` son mínimas, escritas para las pruebas, con datos inventados.

`HiperMegaRed.exe --render carpeta` guarda imágenes PNG de las pantallas en cada estado, en tema claro y oscuro.

## Límites

- No sube la velocidad. Ningún programa supera los megas contratados.
- El reinicio y la señal del cable son solo para el Technicolor CGA2121, y usan el usuario y la clave de la página del módem, que no son los del Wi-Fi.
- El consumo de toda la casa y el tiempo conectado del módem salen de las rutas UPnP del CGA2121. Si no responden, esos datos no se muestran.
- Los cortes se anotan solo mientras la compu está prendida y el programa abierto.
- La medición usa los servidores de Cloudflare. Si piden esperar, no se puede medir hasta entonces.
- Las mediciones gastan datos. Las automáticas vienen activadas (2 por día, hasta unos 85 MB cada una) y se pueden apagar en Ajustes.
- La lista de programas que usan internet es solo de esta compu.
- El módem se maneja por HTTP sin cifrar, así que su clave viaja sin cifrar por la red de la casa.
- Trabaja sobre IPv4. No cambia el canal ni la clave del Wi-Fi.
- La interfaz está solo en español.

## In English

HiperMegaRed is a Windows 11 tray app that tells non-technical users whether their internet connection is working, where the problem is and what to do about it. It is written in C# with .NET 11 and WPF, without NuGet packages. Restarting the modem and reading its cable signal work only with the Technicolor CGA2121.
