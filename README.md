# Bundle Mail

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="src/MultiMail/Assets/carbon-logo-dark.svg">
  <img alt="Bundle Mail" width="242" src="src/MultiMail/Assets/carbon-logo-light.svg">
</picture>

Cliente de correo multicuenta para Linux y Windows en desarrollo con .NET 10, Avalonia y SQLite.

La versión experimental para Linux permite vincular hasta 100 cuentas entre Gmail, Outlook y Hotmail personales e IMAP con TLS implícito. Muestra hasta 50 mensajes recientes de Recibidos por cuenta en una bandeja unificada. Podés filtrar por cuenta, remitente, asunto y estado de lectura. Descarga el texto al abrir un correo y conserva el estado de lectura en el servidor.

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

Además de los requisitos de la demostración, necesitás `/usr/bin/secret-tool`, `/usr/bin/gdbus` (`libsecret-tools` y `libglib2.0-bin` en Ubuntu) y un llavero desbloqueado compatible con Secret Service.

```sh
dotnet run -c Release --project src/MultiMail -p:NuGetLockFilePath=obj/dev.lock.json
```

En **Agregar cuenta**, elegí el proveedor. Gmail y Microsoft requieren [configurar OAuth](#gmail-outlook-y-hotmail). Para Yahoo Mail u otro servidor IMAP, confirmá el servidor y el puerto con tu proveedor (habitualmente 993) antes de ingresar una contraseña de aplicación. La aplicación verifica el certificado TLS y el acceso a Recibidos antes de guardar la clave en el llavero. Si Yahoo no permite generar esa contraseña, esta versión todavía no puede vincular la cuenta.

El perfil local (`$XDG_DATA_HOME/MultiMail`, normalmente `~/.local/share/MultiMail`) registra el identificador, usuario, servidor, puerto, estado y, para OAuth, el identificador del cliente. Las versiones anteriores que solo admiten IMAP no pueden abrir un perfil que ya contenga cuentas OAuth. Para probar esta rama con un perfil separado, iniciá la aplicación con `XDG_DATA_HOME="$HOME/.local/share/bundle-mail-preview"` y usá el subdirectorio `MultiMail` de esa ruta.

**Privacidad local:** `mail.sqlite` guarda sin cifrar las cabeceras consultadas y el texto de los mensajes abiertos que se pueda conservar. Solo el usuario del perfil tiene permisos de acceso. Al iniciar se recuperan hasta 50 cabeceras de Recibidos por cuenta. El presupuesto lógico de 128 MiB excluye índices, páginas y archivos temporales de SQLite. Al agotarse, se descartan primero los textos menos usados y después las cabeceras más antiguas.

Seleccioná una cuenta para recorrer páginas de hasta 50 correos con las flechas. En IMAP también podés elegir la carpeta sobre la lista. La búsqueda por asunto o remitente abarca las cabeceras guardadas de la carpeta actual, incluidas las páginas que ya consultaste. En la bandeja unificada busca en Recibidos de todas las cuentas. El orden se aplica dentro de cada página. La búsqueda local puede conservar mensajes eliminados o movidos en el servidor, en particular con los proveedores OAuth, que aún no sincronizan bajas.

Las consultas se escalonan cada cuatro minutos mientras la ventana esté abierta, incluso minimizada. Al reiniciar, la primera revisión de algunas cuentas puede tardar hasta un ciclo. **Actualizar** o **F5** consulta la cuenta seleccionada o, en la bandeja unificada, todas las cuentas activas. Desde **Cuentas** podés reintentar una consulta en pausa, **Cambiar clave** o **Desvincular** la cuenta. Desvincular elimina la configuración y la clave locales sin borrar mensajes del servidor ni revocar la contraseña en el proveedor.

El lector prefiere texto plano y convierte HTML a texto sin cargar recursos externos. Resalta títulos y abrevia direcciones web largas. Usá **Mostrar enlaces completos** para verlas y copiarlas sin recortes. El lector muestra hasta 100 000 unidades UTF-16. El límite de entrada es de 1 MiB, con un máximo de 512 KiB por parte de texto decodificada en Gmail.

Si falla la lectura de un mensaje que Gmail identifica como texto o HTML sin adjuntos y de hasta 1 MiB, Bundle Mail intenta recuperar el original automáticamente y procesarlo en memoria. Si solo está disponible el resumen de Gmail, el lector muestra el motivo y ofrece **Reintentar lectura**. El resumen y el archivo original quedan fuera de la caché.

**Adjuntos IMAP:** para un mensaje en caché, pulsá **Consultar adjuntos en el servidor**. Se muestran hasta 100 adjuntos y se guardan individualmente en la carpeta que elijas, sin sobrescribir archivos ni abrirlos. El límite por archivo es de 8 MiB decodificados y 12 MiB de transferencia codificada. Las descargas quedan fuera del perfil y se conservan al desvincular la cuenta.

La validación automatizada usa un servidor local con datos ficticios. Quedan pendientes la verificación con proveedores externos, envío y Windows.

### Gmail, Outlook y Hotmail

Esta rama admite Recibidos, paginación y lectura mediante Gmail API y Microsoft Graph. La validación se hizo con proveedores simulados. Todavía faltan otras carpetas y la descarga de adjuntos para estos proveedores. No ingreses tu contraseña habitual de Google o Microsoft en el formulario IMAP.

1. **Google:** en [Google Cloud](https://console.cloud.google.com/), habilitá Gmail API, configurá la pantalla de consentimiento y creá un [cliente OAuth de escritorio](https://developers.google.com/identity/protocols/oauth2/native-app). El permiso solicitado es `https://www.googleapis.com/auth/gmail.readonly`, con acceso sin conexión. Si la aplicación externa está en modo de prueba, agregá las direcciones como usuarios de prueba. En ese modo el permiso de renovación puede expirar a los siete días.
2. **Microsoft:** en [Microsoft Entra](https://entra.microsoft.com/), registrá una aplicación para cuentas personales de Microsoft. En **Autenticación**, agregá la plataforma de aplicaciones móviles y de escritorio con `http://localhost`. Configurá los permisos delegados de Microsoft Graph `Mail.Read`, `User.Read` (identificar la cuenta) y `offline_access`. Usá el identificador de aplicación (cliente). Este flujo de cliente público no usa secreto de Microsoft.
3. Creá `oauth.local.json` en el perfil local, con permisos `600` (`chmod 600 oauth.local.json` desde ese directorio). Reemplazá los valores del ejemplo. Podés omitir el proveedor que no uses y el campo `client_secret` si Google no lo emite. Mantené el archivo fuera del repositorio y no compartas sus valores.

```json
{
  "google": {
    "client_id": "ID-DE-ESCRITORIO.apps.googleusercontent.com",
    "client_secret": "SECRETO-DEL-CLIENTE-DE-ESCRITORIO"
  },
  "microsoft": { "client_id": "ID-DE-APLICACION-EN-FORMATO-UUID" }
}
```

En **Agregar cuenta**, elegí el proveedor y pulsá **Continuar en el navegador**. La opción se habilita al encontrar una configuración válida. El navegador vuelve al equipo mediante `127.0.0.1` (Google) o `localhost` (Microsoft) con un puerto temporal y PKCE. Comprobá la cuenta y los permisos en la pantalla del proveedor.

El token de acceso se mantiene en memoria. El de renovación se guarda en el llavero, asociado al proveedor, la aplicación y la cuenta. Si el permiso vence o se revoca, elegí **Cuentas → Volver a autorizar** con la dirección original. **Desvincular** quita los datos locales; para revocar también el permiso, usá la configuración de seguridad del proveedor.

## Compilación nativa para Linux x64

Instalá Clang y los archivos de desarrollo de zlib. Conservá las bibliotecas `.so` junto al ejecutable.

```sh
dotnet restore src/MultiMail -r linux-x64 -p:PublishAot=true --locked-mode
dotnet publish src/MultiMail -c Release -r linux-x64 -p:PublishAot=true --no-restore -o artifacts/app
./artifacts/app/BundleMail
```

## Pruebas

Para verificar la conexión en Linux se necesitan Python 3, OpenSSL, `dbus-run-session`, `gnome-keyring-daemon`, `gdbus` y `secret-tool`. El servidor IMAP escucha en `127.0.0.1`. Las pruebas usan respuestas HTTP simuladas, un certificado y un llavero temporales, sin cuentas ni registros OAuth reales. `--check-ui` comprueba la bienvenida, el diálogo de vinculación, las cuentas, los filtros y la lectura con datos ficticios.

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
