# MultiMail

Cliente de correo multicuenta en desarrollo para Linux y Windows. El objetivo es revisar de 31 a 100 buzones desde una sola bandeja, mantener las sesiones entre reinicios y descargar el contenido solo al abrirlo.

**Estado: laboratorio local para Linux x64.** Usa cuentas `example.org` y mensajes generados. No conecta con proveedores, no envía correo y no admite credenciales. Los cambios se descartan al cerrar normalmente. La integración de correo real está planificada.

## Probar la bandeja

Con el SDK de .NET 10 y una sesión gráfica (X11 o XWayland en Linux):

```sh
dotnet run -c Release --project lab/MultiMail.Lab -- 100
```

1. Elegí una cuenta o dejá todas. Probá `Sin leer`, buscá `reserva` y pulsá Enter. Vaciá la búsqueda para volver.
2. Abrí un correo, marcalo como leído, archivá otro y recuperalo desde Archivados. Probá también la papelera. No hay borrado permanente.
3. Pasá de página y cambiá de cuenta. Para comparar el consumo, repetí con `1` o `31` en lugar de `100`.

La demo genera 500 cabeceras breves por cuenta. El texto al abrir un mensaje es ilustrativo. La búsqueda local actual reconoce mayúsculas y minúsculas ASCII. Las búsquedas históricas en servidor, HTML y adjuntos pertenecen al plan de producto.

## Compilación nativa en Linux

Requiere SDK .NET 10, Clang, herramientas de enlace y desarrollo de zlib. El ejecutable se usa junto con las bibliotecas `.so` generadas en la misma carpeta. Los archivos de símbolos `.dbg` y `.pdb` son opcionales.

```sh
dotnet restore lab/MultiMail.Lab -r linux-x64 -p:PublishAot=true --locked-mode
dotnet publish lab/MultiMail.Lab -c Release -r linux-x64 -p:PublishAot=true --no-restore -o artifacts/linux-x64
./artifacts/linux-x64/MultiMail.Lab
```

## Documentación

- [Arquitectura, proveedores y etapas](docs/arquitectura.md)
- [Mediciones y comandos reproducibles](docs/mediciones.md)
- [Casos de prueba y seguridad](docs/pruebas.md)
- [Cómo contribuir](CONTRIBUTING.md)

El código se publica para facilitar el desarrollo. El servicio previsto es local. No adjuntes correos reales, tokens, registros de protocolo ni bases de datos a issues o pull requests.
