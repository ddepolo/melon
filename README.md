# Melon 🍈

**Gestor de conexiones para Windows, libre y gratuito.** SSH, archivos por SFTP, Escritorio remoto (RDP), VNC, terminal local, Telnet y puerto serie en una sola ventana, con tus sesiones ordenadas en carpetas. Inspirado en MobaXterm, WinSCP y mRemoteNG.

- Terminal en pestañas que se pueden dividir y mover a otra ventana sin cortar la conexión.
- Explorador SFTP al lado de la terminal: editar archivos del servidor con tu editor, arrastrar desde y hacia el Explorador de Windows.
- Túneles SSH (-L, -R, -D) y salto por bastión para SSH, RDP y VNC.
- Importa las sesiones de MobaXterm, PuTTY y mRemoteNG.
- Sincronización opcional entre PCs, **cifrada de punta a punta** y con **tu propio servidor**: Melon no manda tus datos a ningún servicio de terceros.
- Sin cuentas obligatorias, sin publicidad y sin telemetría.

## Descargar

1. Bajá `Melon-win-x64.zip` de la [última versión](https://github.com/ddepolo/melon/releases/latest) y descomprimilo en cualquier lado.
2. Abrí `Melon.exe`. Se puede usar así, portable, o instalar desde abajo a la derecha: **Melon x.y.z → Instalar en esta PC** (sin permisos de administrador, con actualizaciones automáticas firmadas).

Requiere Windows 10 (1809) o más nuevo, de 64 bits, con el WebView2 Runtime (Windows 11 ya lo trae). No hace falta instalar .NET.

> Windows SmartScreen puede avisar que el programa no es conocido, porque no está firmado con un certificado de pago. Desde **Más información → Ejecutar de todas formas** se abre igual. Si preferís, podés [compilarlo vos](#compilar-y-ejecutar).

## SSH

- Árbol de sesiones con carpetas: crear, editar, duplicar, renombrar y eliminar.
- Mover arrastrando:
  - el centro de una carpeta mete el ítem adentro;
  - el borde superior o inferior de una carpeta lo deja al mismo nivel que ella;
  - el espacio vacío lo manda a la raíz.

  También se puede usar "Subir a…" del menú contextual.
- Usuario opcional: si la sesión no tiene usuario, la terminal pide `login as:` y la contraseña, como MobaXterm o PuTTY. Las preguntas extra del servidor, como un código 2FA, también se responden en la terminal.
- Búsqueda rápida (Ctrl+F) por nombre, host o usuario.
- **Conexión rápida:** el campo de arriba del panel de sesiones (Ctrl+K). Escribís `usuario@host`, `host:puerto` o `rdp host` (también `rdp://usuario@host:puerto` o `mstsc /v:host`) y Enter conecta sin guardar la sesión (Shift+Enter, en ventana aparte). Mientras escribís sugiere las sesiones guardadas y el historial que coinciden; con ↑/↓ se elige. El botón ⋯ (Ctrl+Shift+K) abre la versión con opciones: clave privada y guardar la sesión. También se puede guardar después, desde la pestaña ("Guardar como sesión…").
- **Historial** (`%APPDATA%\Melon\history.json`): registra cada conexión exitosa, sea guardada o rápida, sin contraseñas. Desde ahí podés reconectar, guardar como sesión, mostrar en Sesiones o quitar entradas.
- Terminal SSH en pestañas (xterm.js), con soporte para 256 colores, mouse, htop, vim, etc.
- **Seleccionar texto lo copia y el clic derecho pega**, como en MobaXterm. También funcionan Ctrl+Shift+C/V y Shift+Insert.
- Ctrl+rueda o Ctrl+/− cambia el tamaño de la fuente, y Ctrl+0 lo restablece.
- **Mover una pestaña a una ventana propia y volverla a las pestañas** sin cortar la conexión.
- **Pestañas divididas:** dos sesiones a la vista en una misma pestaña, lado a lado o una arriba de la otra (pueden ser de servidores distintos, y también escritorios remotos). Tres formas:
  - El botón **Dividir** (arriba a la derecha, junto a Archivos): la pestaña queda a la izquierda y la derecha queda libre. El lado libre se llena arrastrando una pestaña de la barra, eligiendo una de las abiertas, o abriendo una sesión (doble clic en el árbol, historial o conexión rápida). El mismo botón cancela el lado libre o separa la división.
  - **Arrastrar una pestaña** de la barra sobre la terminal que está a la vista: al acercarla a un borde se marca dónde va a quedar (izquierda, derecha, arriba o abajo) y al soltarla se divide.
  - Desde el menú de la pestaña → **Dividir al lado con / Dividir abajo con**, o desde el árbol → **Abrir al lado de…**

  Cada panel conserva su conexión. Las acciones de la pestaña (reconectar, archivos, guardar la salida) van al panel activo, que se marca con un borde verde: el último donde hiciste clic o escribiste. Se arrastra el divisor para cambiar los tamaños, y desde el menú se puede **Separar en pestañas**, **Cerrar el panel activo** o cambiar la orientación. Un panel puede dividirse de nuevo (por ejemplo, para tener cuatro).
- **Guardar la salida en un archivo:** desde el menú de la pestaña (para esa terminal) o en Opciones → Terminal (para todas). Va a `Documentos\Melon\Registros` (se puede cambiar), un archivo por pestaña con fecha y nombre de la sesión, en texto plano sin colores, con marcas de conexión y desconexión. Mientras guarda, la pestaña muestra un punto rojo. Lo de programas de pantalla completa (vim, htop, less) no se guarda, queda una marca. Las contraseñas no quedan en el archivo: el servidor no las muestra.
- **Resaltar palabras:** la terminal pinta de colores lo que importa: errores (`error`, `failed`, `denied`, `refused`…) en rojo, advertencias en amarillo, `ok` y `success` en verde, y las direcciones IP en celeste. Las palabras se resaltan enteras (`error` no pinta `terror`) y sin importar mayúsculas. Sólo cambia cómo se ve: lo que copiás y lo que se guarda en los registros queda igual. Las reglas se editan en Opciones → Terminal (palabras separadas por coma o una expresión regular, con color de letra o de fondo, y una línea para probarla), y se puede apagar en una sola pestaña desde su menú (clic derecho).
- Autenticación por contraseña (incluye keyboard-interactive) o por clave privada con passphrase.
- Las contraseñas se guardan cifradas con DPAPI: sólo tu usuario de Windows en esta PC puede leerlas.
- Verificación de la clave del host: pide confirmación la primera vez y avisa si la clave cambia.
- Reconexión: Enter o R en una pestaña desconectada.
- `Melon.exe --open "nombre de sesión"` abre una sesión al iniciar (sirve para accesos directos).
- **Importar de MobaXterm, PuTTY o mRemoteNG:** con el botón de importar del panel de sesiones.
  - MobaXterm: lee su `MobaXterm.ini` o un `.mxtsessions` exportado, con sus carpetas. Las sesiones que usan una credencial guardada de MobaXterm toman su usuario. Las contraseñas no se importan.
  - PuTTY: lee las sesiones guardadas en el registro. Las claves `.ppk` funcionan.
  - mRemoteNG: lee su `confCons.xml` (en `%AppData%\mRemoteNG`) o uno exportado, con sus carpetas y los datos heredados de la carpeta («Heredar»). Trae SSH, RDP y VNC con sus opciones, y **también las contraseñas**: las descifra con la contraseña maestra de fábrica de mRemoteNG, o pide la tuya si le pusiste una (también si cifraste el archivo completo). Lee el formato actual (AES-GCM) y el de versiones viejas (AES-CBC).
  - Muestra una vista previa, puede poner todo dentro de una carpeta y omite las sesiones que ya tenés (mismo usuario, host y puerto).
  - Importa las sesiones SSH, de Escritorio remoto y VNC; las demás (Telnet…) se omiten.
- **Colores por sesión:** clic derecho en una sesión o carpeta → **Color** (rojo para producción, amarillo para pruebas, verde para desarrollo, y otros). Una carpeta pasa su color a las sesiones de adentro que no tienen uno propio. El color se ve en el árbol, abajo de la pestaña y en una línea arriba de la terminal activa, y viaja con la sincronización.
- **Comandos guardados:** el botón **Comandos** (arriba a la derecha), **Ctrl+Shift+Espacio** en una terminal o el menú de la pestaña muestran tus comandos, agrupados, y con un clic se mandan a la terminal activa. Pueden tener varias líneas y datos a completar al usarlos: `{{archivo}}` o `{{líneas:100}}` (con valor por defecto). Cada uno elige si se ejecuta (Enter al final) o queda escrito para completarlo. Se administran desde **Administrar comandos…** y se sincronizan con la cuenta.

## Archivos por SFTP

El botón **Archivos**, arriba a la derecha de las pestañas, abre un explorador SFTP al lado de la terminal. Usa las mismas credenciales con las que te conectaste, sin pedirlas de nuevo.

- **Navegación:** doble clic en una carpeta, Retroceso para subir de nivel, o escribir una ruta (también `~`). Un botón muestra u oculta los archivos ocultos.
- **Editar archivos del servidor:** doble clic o Enter. El archivo se baja a una carpeta temporal y se abre en VS Code (o en Notepad++ o el Bloc de notas si no está). **Cada vez que guardás, se sube solo.** Si el archivo cambió en el servidor mientras lo editabas, te pregunta antes de pisarlo. Con "Editar con…" elegís otro editor y podés dejarlo como predeterminado. Por seguridad no se usa la asociación de Windows, que ejecutaría archivos como `.sh`, `.bat` o `.py` en lugar de editarlos.
- **Subir:** arrastrá archivos o carpetas desde el Explorador de Windows. Si los soltás sobre una carpeta remota, van ahí. También está el botón ↑.
- **Descargar:** con el botón ↓ van a Descargas, y con "Descargar en…" elegís la carpeta. Las carpetas se transfieren completas.
- **Antes de pisar:** tanto al subir como al bajar, pregunta qué hacer con lo que ya existe (reemplazar u omitir).
- **Progreso:** cada transferencia muestra su avance y velocidad, y se puede cancelar.
- **Menú contextual:** renombrar (F2), eliminar (Supr, las carpetas con todo su contenido), permisos (chmod en octal, p. ej. 755), nueva carpeta, nuevo archivo y copiar ruta.
- **Columnas:** nombre, tamaño, fecha de modificación, permisos y propietario (`usuario:grupo`). Los nombres se leen de `/etc/passwd` y `/etc/group`; si no se pueden leer, se muestran los números.
- **Vista doble, como WinSCP:** con el botón de vista doble aparece a la izquierda el panel de esta PC y a la derecha el del servidor.
  - Las flechas → y ← del medio copian la selección hacia un lado o hacia el otro.
  - También se puede arrastrar entre los paneles. Soltar sobre una carpeta copia adentro de esa carpeta.
  - En vista doble, la descarga va a la carpeta abierta en el panel local.
  - El panel local tiene la lista de unidades, abrir en el Explorador, nueva carpeta, renombrar y eliminar (a la Papelera).
- **Ocultar la terminal:** otro botón deja sólo los archivos a todo el ancho. La conexión sigue abierta.
- **Arrastrar al Explorador de Windows** (o al escritorio): los archivos se descargan a una carpeta temporal al soltarlos y el Explorador los copia a su destino. Mientras se descargan, el Explorador espera. Para archivos grandes conviene la flecha ← de la vista doble.
- **Seguir a la terminal:** con el botón de sincronizar activado, cuando hacés `cd` en la terminal el panel va a esa carpeta.
  - Funciona si la shell informa su carpeta. El bash de Debian/Ubuntu ya lo hace, porque pone `usuario@host: ~/carpeta` en el título. También sirve cualquier shell que envíe OSC 7.
  - En otros servidores, se puede agregar esta línea al `~/.bashrc`:

    ```bash
    PROMPT_COMMAND='printf "\e]7;file://%s%s\a" "$HOSTNAME" "$PWD"'${PROMPT_COMMAND:+";$PROMPT_COMMAND"}
    ```
  - Al revés: con clic derecho → "Abrir en la terminal (cd)", la terminal va a la carpeta del panel.

## Sincronización entre PCs

Abajo a la derecha está **Cuenta**, para crear una cuenta (mail y contraseña) o iniciar sesión.

- **Crear la cuenta:** se confirma el mail con un código de 6 dígitos que manda el servidor (vence en 15 minutos). Si el mail ya tiene cuenta, en vez del código llega un aviso.
- **Qué se sincroniza:** sesiones, carpetas, contraseñas y passphrases guardadas, y claves de host conocidas. Las preferencias de cada PC (editor, paneles) no.
- **Cifrado de punta a punta:** todo se cifra en la PC antes de subirse. El servidor no puede leer nada.
- **Tu propio servidor:** Melon no trae ninguno. Se instala el tuyo (PHP + MySQL) con la carpeta `server/`, y su dirección se pone en Cuenta → **Servidor**. Sin cuenta, Melon funciona igual, todo en la PC.
- **Cuándo sincroniza:** al abrir Melon, unos segundos después de cada cambio y cada minuto. Si dos PCs cambian la misma sesión, queda la última que sincroniza.
- **Primera vez en una PC que ya tiene sesiones:** pregunta si combinarlas con las de la cuenta o reemplazarlas. Si reemplaza, guarda antes una copia de respaldo.
- **Rutas de claves privadas:** una ruta dentro de tu carpeta de usuario (`C:\Users\vos\.ssh\…`) se adapta a la carpeta de usuario de cada PC. El archivo de la clave en sí no se sincroniza.
- **Olvidé mi contraseña:** te llega un mail con un link para elegir una nueva. Después, cualquier PC donde la cuenta estuviera abierta te pide la contraseña nueva y no se pierde nada.
- **Registro:** en Cuenta → **Ver registro…** se ve qué subió esta PC, qué llegó de otras (con el nombre de cada sesión o carpeta), los errores y los eventos de la cuenta. Se guardan los últimos 500 eventos de los últimos 90 días, en `%APPDATA%\Melon\sync-log.json`, sin contraseñas.

Instalación del servidor: ver [server/README.md](server/README.md).

## Terminal local, Telnet y puerto serie

Con el **+** del panel de sesiones (o el menú de una carpeta): **Terminal local**, **Telnet** o **Puerto serie (COM)**. Usan la misma terminal que SSH: copiar al seleccionar, pegar con clic derecho, guardar la salida, mover a otra ventana y dividir.

- **Terminal local:** PowerShell, PowerShell 7, CMD, WSL (con opciones como `-d Ubuntu`), Git Bash o cualquier comando, con carpeta inicial. Corre en la pseudoconsola de Windows (ConPTY), la misma que usa Windows Terminal, así que funcionan colores, el cursor y los programas de pantalla completa. Sólo se ofrecen los que están instalados.
- **Telnet:** equipo y puerto (23). Negocia el tamaño de la ventana, el tipo de terminal y el eco. **No cifra nada**, ni la contraseña: sólo para redes de confianza o equipos sin SSH. También desde la conexión rápida: `telnet equipo`.
- **Puerto serie:** COM, velocidad, bits de datos, paridad, bits de parada y control de flujo (XON/XOFF o RTS/CTS). Para consolas de switches, routers y placas.
- **Telnet y serie:** qué manda Enter (CR o CR LF) y eco local para equipos que no devuelven lo que se escribe.
- Al terminar el programa o cortarse la conexión, Enter vuelve a abrirla.
- Viajan con la sincronización.

## Bloqueo

En Opciones → General → **Bloquear Melon**: pide **Windows Hello** (PIN, huella o cara) o una **clave maestra** para usarlo.

- **Cuándo:** al abrir Melon, al ocultarse en la bandeja (cerrar con la X o minimizar, configurable), al bloquear Windows, después de un rato sin usar la PC (5, 15, 30 o 60 minutos, o nunca) y a mano con **Ctrl+L** o desde el ícono de la bandeja.
- **Mientras está bloqueado** se oculta todo (también las ventanas aparte de terminales y túneles) y **las conexiones siguen abiertas**: al desbloquear seguís donde estabas.
- **La clave maestra** se guarda como hash (PBKDF2) sólo en esta PC; no se sincroniza. Si la olvidás, se desbloquea con Windows Hello o con la contraseña de la cuenta de Melon (se comprueba con el servidor).
- Es un **bloqueo de pantalla**: protege de alguien que usa la PC con tu sesión de Windows abierta. Las contraseñas guardadas siguen cifradas con tu usuario de Windows, como siempre.

## Acceso con clave

Para entrar a un servidor con la clave de esta PC en vez de la contraseña: menú de la pestaña conectada (o de la sesión en el árbol) → **Configurar acceso con clave…**

- **Clave de esta PC:** usa una que ya tengas en `%USERPROFILE%\.ssh` (`id_ed25519`, `id_ecdsa`, `id_rsa`…) o crea una nueva ED25519 con el `ssh-keygen` que trae Windows. Nunca pisa una clave existente: la nueva va a `id_ed25519_2`, `_3`, etc. si ya hay una.
- **Passphrase (recomendada):** con passphrase, si alguien copia el archivo de la clave no le sirve. Se puede guardar en Melon (cifrada con tu usuario de Windows, igual que las contraseñas: conecta sin preguntar) o pedirse en cada conexión (más seguro si un programa malicioso entra a la PC).
- **Instalación en el servidor:** con la conexión de la sesión, por SFTP (no depende de la shell del servidor). Crea `~/.ssh` si falta, **agrega** la clave al final de `authorized_keys` sin reescribirlo ni duplicarla, y deja los permisos en 700 / 600. Avisa si la carpeta de usuario la puede escribir otro (sshd rechaza la clave en ese caso).
- **Limitar a una IP (opcional):** agrega `from="IP"` a la línea, así la clave sólo sirve desde ahí. **Detectar** pregunta al servidor con qué IP te ve.
- **Prueba antes de cambiar nada:** entra al servidor sólo con la clave. Si funciona, la sesión pasa a usar la clave (y, si se eligió, se borra la contraseña guardada). Si no, la sesión queda como estaba y se explica por qué.
- **Sincronización:** el archivo de la clave privada no viaja; sólo su ruta. En cada PC conviene correr el asistente: cada una queda con su propia clave y el servidor acepta todas. Para revocar una PC, se borra su línea de `~/.ssh/authorized_keys`.
- **Desactivar el ingreso con contraseña** en el servidor (`PasswordAuthentication no` en `/etc/ssh/sshd_config`) queda a mano y opcional: recién cuando confirmes que entrás con la clave.

## Túneles y salto por bastión

- **Saltar por (bastión, como ProxyJump):** en Editar sesión → **Saltar por** se elige otra sesión guardada. Melon se conecta primero a esa y desde ahí al servidor final, así se llega a máquinas internas que no se ven desde tu PC. El nombre del servidor final lo resuelve el bastión. Se pueden encadenar varios saltos. La terminal, los archivos y los túneles de la sesión usan el salto. Si el bastión no tiene la contraseña guardada, se pide en una ventana.
- **Túneles:** se guardan en cada sesión (Editar sesión → **Túneles**) y viajan con la sincronización.
  - **Local (-L):** un puerto de esta PC lleva a un servicio al que llega el servidor. Ejemplo: `localhost:3307` → `localhost:3306` del servidor, para usar su MySQL sin abrirlo a internet.
  - **Remoto (-R):** un puerto del servidor lleva a algo de esta PC o de tu red.
  - **SOCKS (-D):** un proxy SOCKS5 en esta PC; lo que lo use sale a la red por el servidor.
  - **Cuándo se levantan:** a mano, al conectar la sesión (con las mismas credenciales, sin volver a pedirlas) o al abrir Melon.
- **Ventana de túneles:** abajo a la derecha (**Túneles**), desde el menú de la sesión o desde la bandeja. Muestra el estado y cuántas conexiones pasaron, y permite iniciar, detener, editar y crear túneles.
- Los túneles usan **una conexión propia por sesión**: siguen andando aunque cierres la terminal y con Melon en la bandeja. Si la conexión se corta, se reintenta sola (cada vez más espaciado, hasta 1 minuto). Al salir de Melon se cierran.

## Escritorio remoto (RDP)

- **Nueva sesión:** con el **+** del panel de sesiones → **Escritorio remoto (RDP)**, o desde el menú de una carpeta. Se guarda en el mismo árbol que las SSH, con su ícono, y viaja con la sincronización (contraseña incluida, cifrada).
- **Dentro de una pestaña:** usa el control de Escritorio remoto que trae Windows (el mismo de `mstsc`), así que soporta NLA, certificados y todo lo que soporte tu Windows. Las pestañas RDP se pueden mover a una ventana aparte y volver, sin cortar la conexión.
- **Usuario:** `usuario` o `DOMINIO\usuario`. Si no está en la sesión, o la contraseña no está guardada, se piden al conectar. Si el servidor rechaza la contraseña, se vuelve a pedir.
- **Pantalla:** *Ajustar a la pestaña* (la resolución sigue al tamaño de la pestaña y se reajusta al agrandarla o achicarla, con el escalado de Windows), *Pantalla completa* o *Tamaño fijo*. Desde el menú de la pestaña (o el botón de la ventana aparte) se pasa a pantalla completa; se sale con la barra de conexión de arriba.
- **Compartir:** portapapeles (activado de entrada), discos de esta PC, impresoras y sonido (en esta PC, en el remoto o sin sonido). **Sesión de administración** equivale a `mstsc /admin`.
- **Saltar por:** un escritorio remoto puede ir a través de una sesión SSH (bastión). El escritorio viaja cifrado por SSH, así se llega a una PC de una red interna sin abrir el 3389 a internet.
- **Importar de MobaXterm o mRemoteNG:** también trae las sesiones RDP (de MobaXterm: equipo, puerto y usuario; de mRemoteNG además la contraseña, el dominio y las opciones de pantalla y compartir).

## VNC

- **Nueva sesión:** con el **+** del panel de sesiones → **VNC**, o desde el menú de una carpeta. Puerto 5900 por defecto (5901 es la pantalla `:1`, y así). Va en el mismo árbol, con su ícono, y viaja con la sincronización (contraseña incluida, cifrada).
- **Conexión rápida:** `vnc equipo`, `vnc equipo:1` (pantalla 1 = puerto 5901), `vnc equipo:5905` o `vnc://equipo:puerto`.
- **Servidores:** TightVNC, UltraVNC, RealVNC, x11vnc y TigerVNC, entre otros. Contraseña VNC clásica, o usuario y contraseña (VeNCrypt Plain de TigerVNC). Si el servidor rechaza la contraseña, se vuelve a pedir.
- **Dentro de una pestaña:** usa [noVNC](https://novnc.com) (el mismo cliente que trae Proxmox) dentro de WebView2. Melon abre un puente local (sólo en 127.0.0.1, con una ruta al azar y sólo para su propia página) hacia el servidor, directo o por el bastión.
- **Barra de la pestaña:** Ctrl+Alt+Supr, otras teclas que Windows no deja pasar (tecla Windows, Alt+Tab, Ctrl+Esc, Alt+F4), la escala (*Ajustar a la pestaña*, *Tamaño real* o *Cambiar la resolución remota*) y *Sólo ver*.
- **Opciones:** calidad (alta, normal o baja para conexiones lentas), portapapeles de texto en los dos sentidos, compartir la pantalla con otros que estén mirando, y sólo ver.
- **Saltar por:** VNC no cifra nada, así que conviene ir por una sesión SSH (bastión): así viaja cifrado y no hace falta abrir el 5900.
- Las pestañas VNC se pueden dividir y mover a otra ventana; al moverlas se vuelve a entrar solo, con la misma contraseña.
- **Importar de MobaXterm o mRemoteNG:** también trae las sesiones VNC (equipo y puerto; de mRemoteNG además la contraseña y "sólo ver").

## Hoja de ruta

Ideas para las próximas versiones (cualquiera puede proponer otras o ponerse a trabajar en una, ver [Contribuir](#contribuir)):

- Reconexión automática de las terminales.
- Escribir en varias terminales a la vez (multi-exec).
- Importar `~/.ssh/config`.
- Consolas de las VMs de Proxmox (por la API de Proxmox, sin abrir VNC).
- Integración con RustDesk.
- Versión web, con la misma API de sincronización.

## Compilar y ejecutar

Requisitos: SDK de .NET 10 y el WebView2 Runtime (Windows 11 ya lo trae).

```powershell
dotnet run --project src/Melon
```

Pruebas: `dotnet run --project tests/Melon.TunnelTests` (saltos, túneles, RDP y VNC contra servidores de prueba locales) y, para el servidor de sincronización, las de [server/README.md](server/README.md#pruebas-en-la-pc-sin-mysql).

## Opciones

Con el engranaje del panel de sesiones o con Ctrl+, se abren las Opciones. Los cambios se aplican al momento y son de cada PC.

- **General:**
  - iniciar con Windows (en la versión instalada), arrancando oculto si querés;
  - al cerrar o al minimizar, quedar en la bandeja, junto al reloj. El ícono tiene un menú con las conexiones recientes, conexión rápida, opciones y salir;
  - preguntar antes de cerrar con conexiones abiertas.
  - bloquear Melon con Windows Hello o una clave maestra (ver «Bloqueo»).
- **Terminal:** fuente, tamaño, colores (Melon, Clásico, Solarized, Monokai, Claro), estilo y parpadeo del cursor, líneas de historial, copiar al seleccionar y pegar con clic derecho, las reglas para resaltar palabras, y guardar la salida de todas las terminales (con la carpeta de los registros). Hay una vista previa, y los cambios se ven en las pestañas abiertas.
- **Archivos:** editor, carpeta de descargas, abrir el panel en pestañas nuevas, mostrar ocultos y seguir a la terminal.
- **Conexión:** cada cuánto mandar keepalive y cuánto esperar al conectar.
- **Actualizaciones:** buscar versiones nuevas automáticamente.
- **Datos:** abrir la carpeta de datos, ver y quitar claves de host conocidas (por ejemplo, si reinstalaste un servidor) y borrar el historial.

Melon es de una sola instancia: si ya está abierto, por ejemplo en la bandeja, abrirlo otra vez muestra el que estaba.

## Instalar y actualizar

- **Instalar en una PC:**
  1. Bajar `Melon-win-x64.zip` de la última versión (los [Releases](https://github.com/ddepolo/melon/releases) del repo, o la carpeta de actualizaciones de quien te lo distribuye) y descomprimirlo en cualquier lado.
  2. Abrir `Melon.exe` y tocar abajo a la derecha **Melon x.y.z → Instalar en esta PC**.

  Se instala en `%LOCALAPPDATA%\Programs\Melon`, sin permisos de administrador, con acceso directo en el menú Inicio y, si querés, en el escritorio. Aparece en Configuración → Aplicaciones, desde donde se desinstala. No hace falta instalar .NET, porque el paquete lo trae.
- **Actualizaciones:**
  - La copia instalada busca versiones nuevas al abrir y cada 6 horas: en la carpeta de actualizaciones de su `defaults.json` (ver abajo) o, si no tiene, en los Releases públicos. Cuando hay una, abajo a la derecha aparece **Actualizar a x.y.z**. Con un clic la descarga, la verifica, se cierra y se vuelve a abrir actualizada. Tus sesiones y la configuración no se tocan.
  - **Seguridad:** cada versión va firmada con una clave que está sólo en la PC de quien publica. Melon rechaza cualquier paquete que no esté firmado con esa clave, aunque venga del servidor.

### Publicar versiones (para quien mantiene o distribuye Melon)

- **Si distribuís tu propia versión** (un fork, o una copia para tu empresa con tu servidor de sincronización), necesitás tu propia clave de firma: `dotnet run --project tools/Melon.Publish -- --init-key` la crea y escribe la clave pública en `src/Melon/Update/UpdateKey.cs`. En un fork, cambiá también `PublicUpdatesUrl` en `src/Melon/Update/Updater.cs` para que apunte a tus Releases.
- **Publicar una versión nueva** (desde la PC que tiene la clave):

  ```powershell
  dotnet run --project tools/Melon.Publish -- 1.0.0 "Qué cambió en esta versión"
  ```

  Genera en `publish/updates/` el zip de la versión, `Melon-win-x64.zip` (el link fijo para PCs nuevas) y `latest.json`. Hay que subir los tres a la carpeta de actualizaciones, con **`latest.json` al final**, porque es el que anuncia la versión. La versión tiene que ser mayor que la anterior.
  - **Tus servidores, fuera del código:** si existe `%USERPROFILE%\.melon\defaults.json`, se copia junto a `Melon.exe` en el paquete, y esas copias usan tu servidor de sincronización y tu carpeta de actualizaciones:

    ```json
    { "syncServer": "https://ejemplo.com/melon", "updateUrl": "https://ejemplo.com/melon/updates" }
    ```

    `--defaults <archivo>` usa otro archivo. `--public` arma la versión pública, sin `defaults.json`, en `publish/public/`: sus archivos se suben a un Release del repo.
- **La clave de firma** está en `%USERPROFILE%\.melon\update-signing-key.pem`. **Guardá una copia de respaldo** (gestor de contraseñas o pendrive). Si se pierde, las PCs instaladas ya no aceptan versiones nuevas y habría que reinstalarlas a mano con una clave nueva (`--init-key`).

## Dónde guarda los datos

| Qué | Dónde |
|---|---|
| Sesiones | `%APPDATA%\Melon\sessions.json` |
| Claves de host conocidas | `%APPDATA%\Melon\known_hosts.json` |
| Historial de conexiones | `%APPDATA%\Melon\history.json` |
| Preferencias (panel de archivos, editor, última carpeta local) | `%APPDATA%\Melon\settings.json` |
| Cuenta y estado de la sincronización (token y llave protegidos con DPAPI) | `%APPDATA%\Melon\account.json` |
| Caché de WebView2 | `%LOCALAPPDATA%\Melon\WebView2` |

La variable de entorno `MELON_DATA_DIR` reemplaza `%APPDATA%\Melon`. Sirve para pruebas o para tener otro perfil.

## Estructura

```
src/Melon/
  Models/SessionNode.cs      nodo del árbol (carpeta, SSH, RDP, VNC, terminal local, Telnet o serie)
  Models/SavedCommand.cs     comandos guardados ({{datos}} a completar); Services/CommandStore.cs los guarda
  Dialogs/CommandsDialog.cs  menú de comandos y ventana para administrarlos
  Models/HighlightRule.cs    reglas para resaltar palabras (las pinta wwwroot/terminal.js con decoraciones de xterm.js)
  Services/                  rutas, almacenamiento, DPAPI, known_hosts
  Ssh/SshConnection.cs       conexión SSH.NET + shell (pty)
  Ssh/SshRoute.cs            saltos por bastión, credenciales por diálogo, claves de host
  Ssh/TunnelManager.cs       túneles guardados: conexión propia por sesión, estado y reconexión
  Ssh/KeySetup.cs           acceso con clave: crear (ssh-keygen), instalar por SFTP en authorized_keys y probar
  Terminal/TerminalView.cs   WebView2 + puente con xterm.js
  Terminal/SessionTab.cs     base de las pestañas (estado, título, mover de ventana)
  Terminal/SshTab.cs         une sesión, conexión y vista (credenciales, reconexión, mover de ventana)
  Terminal/SplitTab.cs       pestaña dividida: dos pestañas con divisor, panel activo, anidable
  Terminal/EmptyPaneTab.cs   lado libre del botón «Dividir» (recibe una pestaña arrastrada o una sesión)
  Terminal/SessionLog.cs     guardar la salida en texto plano (AnsiText interpreta la edición de línea)
  Terminal/TermTab.cs        pestaña de terminal local, Telnet o serie (sin SSH)
  Terminal/TermBackends.cs   ConPTY (terminal local), Telnet y puerto serie
  Services/AppLock.cs        bloqueo: clave maestra (hash) y Windows Hello
  Import/                    importar de MobaXterm, PuTTY y mRemoteNG (con descifrado de contraseñas)
  Rdp/RdpControl.cs          control de Escritorio remoto de Windows (mstscax.dll) como ActiveX, por IDispatch
  Rdp/RdpTab.cs              pestaña RDP: credenciales, salto SSH, resolución que sigue a la pestaña, errores
  Vnc/VncTab.cs              pestaña VNC: noVNC en WebView2, credenciales, salto SSH, barra de teclas y escala
  Vnc/VncBridge.cs           puente WebSocket → TCP sólo en 127.0.0.1 (lo que hace websockify)
  wwwroot/                   terminal.html/js/css + xterm.js (lib/), vnc.html/js + noVNC (novnc/)
  Files/                     explorador SFTP, panel local, edición remota, transferencias
  Sync/                      cifrado (VaultCrypto), cliente de la API, servicio de sincronización
  MainWindow / TerminalWindow / Dialogs
server/                      API PHP de sincronización (public/ se sube al servidor) + schema.sql
tests/Melon.SyncTests/       prueba de punta a punta de la sincronización
tests/Melon.TunnelTests/     saltos, túneles, RDP y VNC (directo y por bastión) contra servidores de prueba en 127.0.0.1
tools/Melon.Publish/         publica una versión: compila, arma el zip, lo firma y genera latest.json
  (src/Melon/Update/         instalar, desinstalar y actualizar; UpdateKey.cs = clave pública)
```

Las librerías xterm.js (v6.0.0, licencia MIT) están en `wwwroot/lib/`. noVNC (v1.6.0, licencia MPL 2.0, con pako bajo MIT) está en `wwwroot/novnc/`, junto con su licencia. La lista completa de componentes de terceros y sus licencias está en [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), que también va junto al programa instalado.

## Contribuir

Melon es un proyecto comunitario: **cualquiera puede participar**, y toda ayuda suma.

- **Reportar errores o proponer ideas:** abrí un [issue](https://github.com/ddepolo/melon/issues) contando qué pasó o qué te gustaría.
- **Mejorar el código o la documentación:** hacé un fork, un cambio y un pull request. En [CONTRIBUTING.md](CONTRIBUTING.md) está cómo compilar, probar y qué tener en cuenta.
- **Problemas de seguridad:** no los publiques en un issue; seguí [SECURITY.md](SECURITY.md).

Se aceptan issues y pull requests en español o en inglés.

## Libre y gratis, siempre

Melon nació para reemplazar herramientas pagas por una propia, y la idea es que **siga siendo libre y gratuito para siempre**: sin versión paga, sin funciones bloqueadas, sin publicidad y sin recolectar datos. Cada mejora que se suma queda para todos.

## Autor y licencia

Creado por Diego Depolo ([github.com/ddepolo](https://github.com/ddepolo)) y quienes contribuyen. Software libre bajo licencia MIT: ver [LICENSE.txt](LICENSE.txt), que también va junto al programa instalado y se abre desde la ventana de versión.
