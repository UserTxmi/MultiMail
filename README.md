# MultiMail

Cliente de correo multicuenta para Linux y Windows en desarrollo con .NET 10, Avalonia y SQLite.

El prototipo de Linux permite filtrar, buscar y organizar mensajes en una bandeja unificada. Utiliza 500 mensajes ficticios por cuenta y descarta los cambios al cerrar. La conexión con proveedores de correo está pendiente.

## Ejecución

Requiere el SDK de .NET 10.0.405 y una sesión gráfica X11 o XWayland. El argumento indica la cantidad de cuentas simuladas: `1`, `31` o `100`.

```sh
dotnet run -c Release --project lab/MultiMail.Lab -- 100
```

## Compilación nativa para Linux x64

Instalá Clang y los archivos de desarrollo de zlib. Conservá las bibliotecas `.so` junto al ejecutable.

```sh
dotnet restore lab/MultiMail.Lab -r linux-x64 -p:PublishAot=true --locked-mode
dotnet publish lab/MultiMail.Lab -c Release -r linux-x64 -p:PublishAot=true --no-restore -o artifacts/linux-x64
./artifacts/linux-x64/MultiMail.Lab
```

## Pruebas

`--check` verifica la base de datos y ejecuta una simulación de carga. Las otras dos opciones requieren una sesión gráfica.

```sh
./artifacts/linux-x64/MultiMail.Lab --check
./artifacts/linux-x64/MultiMail.Lab --check-ui
./artifacts/linux-x64/MultiMail.Lab --measure 100
```
