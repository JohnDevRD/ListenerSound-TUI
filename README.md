# ListenerSound

Aplicación TUI (Terminal User Interface) para disparar eventos de audio desde múltiples PCs cliente hacia un servidor central vía TCP.

Ideal para presentaciones, eventos en vivo, teatro, podcasts, o cualquier escenario donde necesites reproducir audios desde distintas ubicaciones con solo presionar una tecla.

## Arquitectura

```
┌─────────────────────┐       TCP        ┌─────────────────────┐
│  PC Cliente 1       │ ──────────────▶  │                     │
│  Presiona F4        │                  │   PC Servidor       │
│                     │                  │                     │
│  PC Cliente 2       │ ──────────────▶  │   Reproduce audio   │
│  Presiona Space     │                  │   asignado a cada   │
│                     │                  │   cliente           │
│  PC Cliente 15      │ ──────────────▶  │                     │
│  Presiona Enter     │                  └─────────────────────┘
└─────────────────────┘
```

- **Servidor**: Escucha conexiones TCP, recibe triggers y reproduce los audios asignados a cada cliente mediante NAudio.
- **Cliente**: Se conecta al servidor, detecta la tecla configurada y envía el trigger.

## Requisitos

- Windows 10/11 (NAudio requiere Windows Media Foundation)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Altavoces o sistema de audio en el servidor

## Instalación

```bash
git clone https://github.com/tuusuario/ListenerSound.git
cd ListenerSound
dotnet build
```

## Uso

### Servidor

```bash
dotnet run -- server
```

### Cliente

```bash
dotnet run -- client
```

O ejecutar el binario compilado:

```bash
ListenerSound server
ListenerSound client
```

Con el modo ya guardado, hacer doble clic en `ListenerSound.exe` (sin argumentos) inicia **directamente en segundo plano**, sin mostrar la ventana de consola: el programa queda en la bandeja del sistema y la ventana se abre al hacer doble clic en el ícono (o clic derecho → *Abrir ListenerSound*). Si volvés a ejecutar el `.exe` mientras ya está abierto, solo se muestra la instancia existente (una por modo). La primera vez, sin `app-settings.json`, se muestra el menú para elegir Servidor/Cliente. Pasar `server` o `client` como argumento abre la ventana visible.

## Configuración

### Servidor (`server-config.json`)

Define el puerto, la carpeta de audios y qué audio reproduce cada cliente:

```json
{
  "Port": 5000,
  "AuthToken": "",
  "AllowedIps": [],
  "AudioFolder": "C:\\Audios",
  "Clients": [
    {
      "Id": "PC1",
      "AudioFile": "bienvenida.wav",
      "Description": "Mensaje de bienvenida"
    },
    {
      "Id": "PC2",
      "AudioFile": "aplausos.mp3",
      "Description": "Aplausos"
    }
  ],
  "Schedules": [
    {
      "Id": "S1",
      "AudioFile": "campana.wav",
      "Description": "Campana cada hora",
      "IntervalValue": 1,
      "IntervalUnit": "horas",
      "Repeat": true,
      "DailyTime": "08:00",
      "Enabled": true
    }
  ]
}
```

- `AuthToken`: si está vacío, no se exige autenticación; si tiene valor, todos los clientes deben usar el mismo token.
- `AllowedIps`: lista opcional de IPs permitidas (vacía = permitir todas).

### Cliente (`client-config.json`)

Cada PC cliente tiene su propio archivo de configuración:

```json
{
  "ServerIp": "192.168.1.100",
  "ServerPort": 5000,
  "ClientId": "PC1",
  "AuthToken": "",
  "TriggerKey": "F4",
  "Description": "Mensaje de bienvenida"
}
```

> **Nota**: `client-config.example.json` es la plantilla versionada. `client-config.json` contiene la configuración local de cada PC (en este repo está versionado aunque figure en `.gitignore`).

### Editor de configuración integrado

Presioná **C** dentro de la TUI (tanto en servidor como cliente) para abrir un menú interactivo donde podés modificar toda la configuración sin editar archivos JSON manualmente. El editor valida puertos (1–65535), intervalos mayores que cero y campos obligatorios; al agregar o editar un cliente avisa si el archivo de audio no existe en la carpeta configurada.

En el servidor, al agregar o editar un cliente o una programación, **el archivo de audio se elige de una lista** con los audios encontrados en la carpeta configurada (`.wav`, `.mp3`, `.aif`, `.aiff`), en vez de escribir el nombre a mano. La lista permite **escribir para filtrar** (búsqueda), marca el audio actual al editar y ofrece las opciones *Escribir nombre/ruta manualmente…* y *Cancelar*. Si la carpeta no existe o no tiene audios, avisa y deja escribir el nombre manualmente.

## Teclas disponibles y Disparo Global

- Podés configurar cualquier `ConsoleKey` de .NET: `F1`-`F24`, `A`-`Z`, `0`-`9`, `Spacebar`, `Enter`, `Tab`, etc.
- **Disparo Global**: En el cliente, la tecla se registra globalmente en Windows mediante P/Invoke (`RegisterHotKey`). Podés disparar el audio mientras usás cualquier otra aplicación en pantalla completa o con foco (navegadores, juegos, presentaciones), **con la ventana visible, minimizada u oculta en la bandeja**. La tecla no depende del foco ni de que la consola esté a la vista.
- **Respaldo por sondeo**: además de `RegisterHotKey`, el cliente consulta el estado de la tecla configurada con `GetAsyncKeyState`. Si otra aplicación ya reservó esa tecla (o se trata de `F12`), el disparo sigue funcionando mediante este sondeo mientras ListenerSound esté abierto; si la tecla se libera luego, se vuelve a reservar. Ambas vías se deduplican para no enviar dos disparos por una misma pulsación.
- Si `TriggerKey` tiene un nombre inválido (por ejemplo editando el JSON a mano), el cliente no asigna tecla ni cae en F4; quedan registrados los detalles en `listenersound.log`.

## Segundo Plano y Bandeja del Sistema (Tray)

Tanto en modo **Servidor** como en modo **Cliente**, ListenerSound incluye integración nativa con la bandeja del sistema de Windows:

- **Inicio en segundo plano**: una vez guardado el modo, al ejecutar el `.exe` sin argumentos (doble clic o acceso directo en la carpeta de inicio de Windows) no se abre ninguna ventana: queda solo el ícono en la bandeja y la app funcionando. La ventana aparece recién cuando el usuario hace doble clic en el ícono o elige *Abrir ListenerSound*.
- **Instancia única**: si ya hay una instancia de ese modo en ejecución, volver a ejecutar el `.exe` no crea otra: le pide a la existente que muestre su ventana.
- **Segundo plano**: Al minimizar la consola o hacer clic en el botón de cerrar (`X`), la ventana se oculta a la bandeja del sistema y continúa ejecutándose (el servidor sigue escuchando conexiones y el cliente sigue atento a los disparos). Windows no permite cancelar el cierre de una consola, así que al cerrar con `X` la app se relanza automáticamente en segundo plano (las conexiones se restablecen solas en unos segundos).
- **Restaurar ventana**: Hacé doble clic en el ícono de ListenerSound en la bandeja o clic derecho → *Abrir ListenerSound*.
- **Cierre definitivo**: Presioná `ESC` dentro de la aplicación o usá clic derecho en el ícono de la bandeja → *Salir*.

## Programación de audios

El servidor permite reproducir audios automáticamente de dos formas, configurables desde el menú `C`:

- **Repetición activada** (`Repeat: true`): se reproduce cada cierto intervalo (segundos, minutos u horas). Al iniciar el servidor, cada programación habilitada espera su intervalo antes del primer disparo.
- **Repetición desactivada** (`Repeat: false`): se reproduce **una sola vez al día**, a la hora indicada en `DailyTime` (formato `HH:mm`, por ejemplo `"08:00"`). Si el servidor arranca después de esa hora, espera al día siguiente; si ya se reprodujo hoy, no vuelve a sonar hasta mañana.

Desde el editor podés activar o desactivar la repetición, elegir la hora diaria, y activar/desactivar cada programación conservando su configuración actual. Las configuraciones viejas sin `Repeat` se consideran repetitivas (`true`) para no cambiar su comportamiento.

## Tests

```bash
dotnet restore ListenerSound.Tests/ListenerSound.Tests.csproj --source https://api.nuget.org/v3/index.json
dotnet test ListenerSound.Tests/ListenerSound.Tests.csproj --no-restore
```

## Licencia

[MIT](LICENSE)
