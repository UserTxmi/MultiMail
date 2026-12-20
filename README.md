# MultiMail

Cliente de correo multicuenta para Linux y Windows en desarrollo con .NET 10, Avalonia y SQLite.

La versión experimental para Linux permite vincular hasta 100 cuentas IMAP con TLS implícito. Muestra los últimos 50 mensajes de Recibidos por cuenta en una bandeja unificada. Podés filtrar por cuenta, remitente, asunto y estado de lectura. Solo descarga el texto al abrir un correo y conserva el estado de lectura en el servidor.

## Ejecución

Requiere el SDK de .NET 10.0.405, una sesión gráfica X11 o XWayland, `/usr/bin/secret-tool` (`libsecret-tools` en Ubuntu) y un llavero desbloqueado compatible con Secret Service.

```sh
dotnet run -c Release --project src/MultiMail -p:NuGetLockFilePath=obj/dev.lock.json
```

En **Agregar cuenta**, elegí Yahoo Mail u otro servidor IMAP. Confirmá el servidor y el puerto con tu proveedor (habitualmente 993) antes de ingresar una contraseña de aplicación. La aplicación verifica el certificado TLS y el acceso a Recibidos antes de guardar la clave en el llavero. El perfil local (`$XDG_DATA_HOME/MultiMail`, normalmente `~/.local/share/MultiMail`) registra el identificador, usuario, servidor, puerto y estado de cada cuenta. Los mensajes se mantienen en memoria mientras la aplicación está abierta.

Las consultas se escalonan cada cuatro minutos mientras la ventana esté abierta, incluso minimizada. Al reiniciar, la primera revisión de algunas cuentas puede tardar hasta un ciclo. Para consultar antes, seleccioná la cuenta y pulsá **Actualizar**. También podés **Cambiar clave** o **Desvincular** la cuenta. Desvincular elimina la configuración y la clave locales sin borrar mensajes del servidor ni revocar la contraseña en el proveedor.

El lector admite partes de texto plano de hasta 1 MiB y muestra hasta 100 000 caracteres. La validación automatizada usa un servidor local con datos ficticios. Quedan pendientes la verificación con proveedores externos, OAuth para Gmail y Outlook, otras carpetas, HTML, adjuntos, búsqueda histórica, envío y Windows.

## Compilación nativa para Linux x64

Instalá Clang y los archivos de desarrollo de zlib. Conservá las bibliotecas `.so` junto al ejecutable.

```sh
dotnet restore src/MultiMail -r linux-x64 -p:PublishAot=true --locked-mode
dotnet publish src/MultiMail -c Release -r linux-x64 -p:PublishAot=true --no-restore -o artifacts/app
./artifacts/app/MultiMail
```

## Pruebas

Para verificar la conexión en Linux se necesitan Python 3, OpenSSL, `dbus-run-session`, `gnome-keyring-daemon` y `secret-tool`. El servidor escucha en `127.0.0.1` y las pruebas crean un certificado y un llavero temporales. `--check-ui` abre la interfaz con un perfil vacío.

```sh
./artifacts/app/MultiMail --check-ui
dotnet build tests/Connection -c Release -p:NuGetLockFilePath=obj/tests.lock.json
python3 -I -B tests/Connection/run.py
```

El laboratorio independiente simula 1, 31 o 100 cuentas con 500 mensajes ficticios por cuenta. Permite probar la organización de mensajes y descarta los cambios al cerrar.

```sh
dotnet run -c Release --project lab/MultiMail.Lab -p:NuGetLockFilePath=obj/dev.lock.json -- 100
dotnet run -c Release --project lab/MultiMail.Lab -p:NuGetLockFilePath=obj/dev.lock.json -- --check
```
