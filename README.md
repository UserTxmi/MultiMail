# Bundle Mail

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="src/MultiMail/Assets/carbon-logo-dark.svg">
  <img alt="Bundle Mail" width="242" src="src/MultiMail/Assets/carbon-logo-light.svg">
</picture>

Cliente de correo multicuenta para Linux y Windows en desarrollo con .NET 10, Avalonia y SQLite.

La versión experimental para Linux permite vincular hasta 100 cuentas IMAP con TLS implícito. Muestra los últimos 50 mensajes de Recibidos por cuenta en una bandeja unificada. Podés filtrar por cuenta, remitente, asunto y estado de lectura. Solo descarga el texto al abrir un correo y conserva el estado de lectura en el servidor.

![Cuentas de demostración y panel de detalle](.github/images/cuentas.png)

## Probar la interfaz

Con el SDK de .NET 10.0.405 y una sesión gráfica X11 o XWayland, podés explorar 12 cuentas y 96 mensajes ficticios. La demostración usa un perfil temporal, sin conexiones al correo ni acceso al llavero.

```sh
dotnet run -c Release --project src/MultiMail -p:NuGetLockFilePath=obj/dev.lock.json -- --demo
```

En **Cuentas**, buscá por usuario o servidor y elegí el tamaño de las tarjetas con **S**, **M** o **L**. **Abrir Recibidos** filtra la bandeja por esa cuenta. Para volver a la bandeja unificada, elegí **Todas las cuentas**. En **Recibidos** y **Sin leer**, usá **Ctrl+F** para buscar por asunto o remitente y arrastrá el separador para ajustar el ancho del lector.

En **Cuentas → Personalizar** podés cambiar la portada, asignar un alias local y marcar la cuenta para mostrarla primero. La aplicación recuerda la pestaña, la cuenta seleccionada, el orden y el tamaño de las tarjetas en `preferences.json`, dentro del perfil local. Los términos de búsqueda no se guardan. En la demostración los cambios se descartan al cerrar.

![Bandeja unificada y lector con mensajes ficticios](.github/images/recibidos.png)

## Conectar cuentas en Linux

Además de los requisitos de la demostración, necesitás `/usr/bin/secret-tool` (`libsecret-tools` en Ubuntu) y un llavero desbloqueado compatible con Secret Service.

```sh
dotnet run -c Release --project src/MultiMail -p:NuGetLockFilePath=obj/dev.lock.json
```

En **Agregar cuenta**, elegí Yahoo Mail u otro servidor IMAP. Confirmá el servidor y el puerto con tu proveedor (habitualmente 993) antes de ingresar una contraseña de aplicación. La aplicación verifica el certificado TLS y el acceso a Recibidos antes de guardar la clave en el llavero. El perfil local (`$XDG_DATA_HOME/MultiMail`, normalmente `~/.local/share/MultiMail`) registra el identificador, usuario, servidor, puerto y estado de cada cuenta.

**Privacidad local:** `mail.sqlite` guarda sin cifrar las cabeceras consultadas y el texto de los mensajes abiertos que se pueda conservar. Solo el usuario del perfil tiene permisos de acceso. Al iniciar se recuperan hasta 50 cabeceras de Recibidos por cuenta. El presupuesto lógico de 128 MiB excluye índices, páginas y archivos temporales de SQLite. Al agotarse, se descartan primero los textos menos usados y después las cabeceras más antiguas.

Seleccioná una cuenta para abrir el menú de carpetas sobre la lista. Las flechas recorren páginas de hasta 50 correos. La búsqueda por asunto o remitente abarca las cabeceras guardadas de la carpeta actual, incluidas las páginas que ya consultaste. En la bandeja unificada busca en Recibidos de todas las cuentas. Los cambios del servidor en páginas antiguas pueden tardar en reflejarse hasta que vuelvas a consultarlas. El orden se aplica dentro de cada página.

Las consultas se escalonan cada cuatro minutos mientras la ventana esté abierta, incluso minimizada. Al reiniciar, la primera revisión de algunas cuentas puede tardar hasta un ciclo. **Actualizar** o **F5** consulta la cuenta seleccionada o, en la bandeja unificada, todas las cuentas activas. Desde **Cuentas** podés reintentar una consulta en pausa, **Cambiar clave** o **Desvincular** la cuenta. Desvincular elimina la configuración y la clave locales sin borrar mensajes del servidor ni revocar la contraseña en el proveedor.

El lector prefiere texto plano y convierte HTML a texto sin cargar recursos externos. Admite partes de hasta 1 MiB y muestra hasta 100 000 caracteres. Para un mensaje en caché, pulsá **Consultar adjuntos en el servidor**. Se muestran hasta 100 adjuntos y se guardan individualmente en la carpeta que elijas, sin sobrescribir archivos ni abrirlos. El límite por archivo es de 8 MiB decodificados y 12 MiB de transferencia codificada. Las descargas quedan fuera del perfil y se conservan al desvincular la cuenta.

La validación automatizada usa un servidor local con datos ficticios. Quedan pendientes la verificación con proveedores externos, envío y Windows.

### Acceso con Google y Microsoft en desarrollo

La rama experimental incluye el flujo OAuth de escritorio con PKCE, retorno al equipo local y pruebas con proveedores simulados. **Continuar en el navegador** permanece deshabilitado mientras falten los módulos de acceso o el registro local de la aplicación. No ingreses tu contraseña habitual de Google o Microsoft en el formulario IMAP.

El registro previsto para Google es un cliente de escritorio con Gmail API y `gmail.readonly`. Para las cuentas personales de Outlook y Hotmail se usa Microsoft Graph con `Mail.Read`, `User.Read` para identificar la cuenta y `offline_access` para renovar el acceso. El navegador vuelve a `127.0.0.1` para Google o `localhost` para Microsoft, con un puerto temporal. Las pruebas automatizadas nunca necesitan registros ni cuentas reales.

## Compilación nativa para Linux x64

Instalá Clang y los archivos de desarrollo de zlib. Conservá las bibliotecas `.so` junto al ejecutable.

```sh
dotnet restore src/MultiMail -r linux-x64 -p:PublishAot=true --locked-mode
dotnet publish src/MultiMail -c Release -r linux-x64 -p:PublishAot=true --no-restore -o artifacts/app
./artifacts/app/BundleMail
```

## Pruebas

Para verificar la conexión en Linux se necesitan Python 3, OpenSSL, `dbus-run-session`, `gnome-keyring-daemon` y `secret-tool`. El servidor escucha en `127.0.0.1` y las pruebas crean un certificado y un llavero temporales. `--check-ui` comprueba la bienvenida, el diálogo de vinculación, las cuentas, los filtros y la lectura con datos ficticios.

```sh
./artifacts/app/BundleMail --check-ui
dotnet build tests/Connection -c Release -p:NuGetLockFilePath=obj/tests.lock.json
python3 -I -B tests/Connection/run.py
```

El laboratorio independiente simula 1, 31 o 100 cuentas con 500 mensajes ficticios por cuenta. Permite probar la organización de mensajes y descarta los cambios al cerrar.

```sh
dotnet run -c Release --project lab/MultiMail.Lab -p:NuGetLockFilePath=obj/dev.lock.json -- 100
dotnet run -c Release --project lab/MultiMail.Lab -p:NuGetLockFilePath=obj/dev.lock.json -- --check
```
