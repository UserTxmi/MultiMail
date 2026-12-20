# Laboratorio de capacidad

Linux x86-64, SDK .NET 10.0.405, .NET 10.0.16, Avalonia 12.2.2 y SQLite mediante Microsoft.Data.Sqlite 10.0.16. Mediciones de referencia del 20/12/2026 en un solo equipo. El prototipo se compiló con Native AOT y renderizado por software en X11. Tamaño instalado del ejecutable y sus tres bibliotecas nativas: aproximadamente **35 MiB** sin símbolos ni herramientas de desarrollo.

| Cuentas | Cabeceras | RSS a los 3 s | Pico RSS | SQLite | p95 página de 50 | Buscar sin coincidencias |
|---:|---:|---:|---:|---:|---:|---:|
| 1 | 500 | 73,1 MiB | 78,6 MiB | 0,12 MiB | 0,095 ms | 0,3 ms |
| 31 | 15.500 | 84,2 MiB | 90,0 MiB | 2,43 MiB | 0,113 ms | 8,3 ms |
| 100 | 50.000 | 81,8 MiB | 87,6 MiB | 7,79 MiB | 0,120 ms | 29,9 ms |

Una ejecución por tamaño, cada una en un proceso nuevo. Hay variación entre arranques: en otra corrida con 100 cuentas se midieron 85,8 MiB. RSS incluye memoria compartida residente y se mide con la ventana abierta. No se deduce de estos valores que 100 cuentas consuman menos que 31. En la primera comparación con 100 buzones, compilación administrada y configuración gráfica automática se midieron 210,9 MiB; con renderizado por software, 139,4 MiB antes de compilar a código nativo.

SQLite incluye los archivos de la carpeta temporal después de crear los datos y reabrir la base. Asuntos e identificadores ficticios cortos. Se recorre la bandeja completa y se comprueba que no falten ni se repitan claves; el p95 mide consulta y materialización, excluye dibujo. Búsqueda completa: una consulta local sin coincidencias. El laboratorio usa una sola carpeta por fila y operaciones locales síncronas. No modela MIME, OAuth, TLS, red, concurrentes reales, adjuntos, caché cifrada ni la relación entre múltiples etiquetas y un mensaje. El coste de esos componentes está pendiente.

## Reproducir con el ejecutable del README

```sh
./artifacts/linux-x64/MultiMail.Lab --check
./artifacts/linux-x64/MultiMail.Lab --check-ui
./artifacts/linux-x64/MultiMail.Lab --measure 1
./artifacts/linux-x64/MultiMail.Lab --measure 31
./artifacts/linux-x64/MultiMail.Lab --measure 100
```

`--check` funciona sin pantalla. Prueba duplicados y fechas empatadas, aislamiento por cuenta, filtros literales, estados de lectura, archivado, papelera, restauración, límite de página y recorrido completo. `--check-ui` prueba selección de cuenta y mensaje, búsqueda y archivo en la ventana real. Ambos se ejecutaron en Linux. `--gpu` vuelve a la selección gráfica automática en Linux.

## Simulación de sincronización

`--check` simula 15 rondas de 240 segundos con 6 trabajos simultáneos, hasta 3 por proveedor y turnos espaciados. Se modela una duración fija de revisión por cuenta. En 100 cuentas son 25 revisiones/minuto o 36.000 al día, sin contar paginación, altas ni acciones manuales. Una revisión puede requerir varios comandos o peticiones. La simulación conserva los turnos vencidos para mostrar la saturación; el planificador real deberá consolidarlos.

| Escenario sintético | p95 entre revisiones terminadas | Peor demora desde el turno |
|---|---:|---:|
| 31 o 100 cuentas, 1 s por operación, un proveedor | 240 s | 1 s |
| 100 cuentas, 20 a 10 s y 80 a 1 s, tres proveedores distribuidos | 240 s | 10 s |
| 100 cuentas a 10 s, un proveedor | 335,2 s | 1.407,2 s |

En el caso lento, 3 operaciones cada 10 s permiten 18 revisiones/minuto y se necesitan 25. Agrupar turnos vencidos evita acumular trabajo, aunque el servicio seguirá atrasado. Los intervalos simulados no miden llegada de correos ni latencia de notificación.

## Objetivos provisionales para el piloto conectado

- En condiciones normales, 95 % de avisos de INBOX en 5 minutos desde que el mensaje es visible en el proveedor. Registrar también el peor caso y exponer la última sincronización por cuenta. Medir por separado la suspensión, desconexión y limitación por proveedor.
- Con 100 cuentas, apuntar a RSS estable de hasta 150 MiB en reposo y menos de 1 % de un núcleo de CPU de media sin interacción. Verificar también minimizada, picos al abrir HTML, tráfico diario, reconexiones y crecimiento tras 24 h. Ajustar si falla; aún sin validación conectada.
- Presupuesto inicial de 128 MiB para caché local administrada, excluidos programa y archivos guardados por el usuario. Probar con cabeceras largas, crecimiento del WAL y disco casi lleno.
