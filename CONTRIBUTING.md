# Trabajo en el repositorio

Partí del commit asignado de `main` y usá una rama independiente por tarea. Limitá el cambio al alcance acordado. Los cambios se integran tras revisar el diff, verificar las pruebas y confirmar que no contienen datos personales. No hagas push directo a `main`, no reescribas ramas de terceros y no mezcles refactorizaciones con una entrega funcional.

- Incluí en el pull request objetivo, caso positivo y negativo, comandos y resultados, limitaciones y efecto sobre memoria, disco o red cuando corresponda.
- Usá datos sintéticos y direcciones `example.org`. Sin cuentas reales, capturas de bandejas personales, secretos, tokens, binarios, trazas o resultados de compilación. Revisá autor y correo públicos de Git antes del primer push.
- Conservá las dependencias fijadas. Tras modificar paquetes revisá también los archivos de bloqueo. Los de la rama principal están generados para la publicación nativa `linux-x64`; si una restauración para otro destino los modifica, regenerá con el comando de restauración del README sin `--locked-mode` y verificá el diff.
- Ejecutá la compilación Release y `--check`. Para cambios gráficos, añadí `--check-ui` en una sesión gráfica y probá la navegación manual. La prueba `--measure` abre y cierra la ventana automáticamente.
- No hace falta acceder a ningún proveedor para ejecutar el laboratorio ni sus pruebas.
