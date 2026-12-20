# MultiMail · Decisiones para la primera versión personal

**Fecha:** 20/12/2026. **Estado:** diseño elegido para el piloto; solo el laboratorio local está implementado. El equipo Linux es la primera plataforma de prueba. Windows usará el mismo núcleo. Todo el correo viaja directamente entre el dispositivo y el proveedor. Sin servidor propio, cuenta de MultiMail, telemetría ni servicio en la nube adicional.

## Alcance y orden de trabajo

| Etapa | Resultado para probar | Condición para avanzar |
|---|---|---|
| 0 · Laboratorio disponible | Bandeja local de 1, 31 o 100 cuentas ficticias, filtros, búsqueda local y organización reversible. | Ejecutar pruebas y guardar una línea de base de memoria y disco. |
| 1 · Lectura conectada en Linux | Alta, prueba de conexión, llavero, listado y lectura de INBOX sin modificar el servidor. Empezar con IMAP de prueba y Yahoo elegible. Preparar en paralelo los registros OAuth de Google y Microsoft. | Una cuenta persiste al reiniciar; apagar red, bloquear llavero y reconectar sin perder la vinculación. Ninguna contraseña en la base. |
| 2 · Bandeja multicuenta | Gmail API, Outlook por Graph e IMAP. Filtros por cuenta, sin leer, avisos agrupados, última revisión, pausa y reparación por cuenta. Minimizar mantiene las revisiones; salir las detiene. | Piloto con pocos buzones, renovación silenciosa y escalado gradual. Sin avisos masivos al añadir cuentas. |
| 3 · Primera versión de uso diario | Marcar, archivar, mover, papelera, restaurar, visor HTML limitado, adjuntos a demanda y búsqueda histórica en servidor. | Cumplir [pruebas](pruebas.md) y presupuestos de rendimiento en Linux con red. Evitar borrado definitivo. |
| 4 · Windows | Compilar en Windows, integrar almacenamiento protegido y avisos, repetir pruebas y empaquetar. | Validación en Windows real. Las sesiones se autorizan por equipo; no copiar tokens entre máquinas. |
| 5 · Envío opcional | Redacción, respuesta y SMTP autenticado para proveedores estándar; rutas oficiales Gmail y Graph para esos conectores. | Solicitar permisos adicionales solo cuando corresponda. Comprobar remitente, duplicados y entrega incierta. |

La prioridad inicial es monitorear Recibidos. Las otras carpetas se actualizan al abrirlas. Los filtros del proveedor que aparten mensajes antes de llegar a Recibidos pueden dejarlos fuera de los avisos; contemplar luego suscripción selectiva por carpeta. Sin copia completa para leer sin conexión.

## Componentes y límites

Un solo proceso de escritorio, con tareas asíncronas cancelables y presupuestos compartidos. Nada queda ejecutándose tras Salir. En esta etapa `lab/MultiMail.Lab` contiene la interfaz descartable y la carga simulada; `src/MultiMail.Core` contiene la proyección SQLite del laboratorio. Separar el almacenamiento de los contratos del dominio antes de incorporar los conectores.

| Componente de producto | Responsabilidad | Elección |
|---|---|---|
| Desktop | Lista virtualizada, lector único y bandeja del sistema; trabajo de red y disco fuera del hilo visual. | Avalonia 12, C# y .NET 10 LTS. Linux: renderizado por software de partida. Validar consumo de CPU al desplazarse. |
| Core | Identidad, capacidades, cambios, planificación y estados. | Funciones de sincronizar, listar, abrir parte, buscar y aplicar acción. Capacidades declaradas por adaptador. El envío es un contrato separado. |
| Providers | Traducir carpetas, etiquetas, cursores y límites. | MailKit/MimeKit para IMAP, MIME y SMTP futuro; HTTP compartido y JSON generado en compilación para Google y Microsoft. No construir un parser IMAP propio. |
| Storage | Proyección, cursores, acciones pendientes, cuota y migraciones. | SQLite, índices de orden y cuenta, transacciones cortas con un escritor. Páginas por cursor estable de 50; primera carga de 50 por cuenta y ampliación gradual hasta 500 recientes. |
| Platform | OAuth, almacenamiento protegido, bloqueo de instancia y notificaciones. | Navegador del sistema, Secret Service en Linux; DPAPI de usuario en Windows con archivos protegidos por ACL. |

Se eligió esta combinación por el soporte de protocolos, la portabilidad y las [mediciones locales](mediciones.md). Evitamos incluir un navegador completo por el coste base de RAM y disco. Qt 6 Widgets queda como alternativa si el coste de la interfaz supera los límites. Native AOT es la vía preferida de empaquetado: hay que validar compatibilidad de MailKit, MIME, MSAL, almacenamiento de secretos y parsing HTML en cada incorporación. Si una dependencia requiere generación dinámica, comparar una compilación administrada antes de decidir. Mantener certificados, TLS y comprobaciones de identidad incluso si implican más coste.

## Conectores y vinculación

| Servicio | Vinculación y sincronización previstas | Cautelas |
|---|---|---|
| Gmail | Cliente OAuth de escritorio propio, Gmail API, acceso offline. `gmail.modify` para leer y organizar. Usar `history.list`, paginar y guardar `historyId` al completar. Etiquetas por mensaje, archivar quitando INBOX y eliminar mediante papelera. | El alcance también habilita envío; no exponer envío en v1. Para un piloto estrictamente de lectura, `gmail.readonly` en cuentas de prueba implica volver a consentir al ampliar. `gmail.metadata` carece de cuerpos. Ante 404 del historial, reconstruir la ventana con un punto de partida consistente y reproducir cambios concurrentes. |
| Outlook.com / Microsoft 365 | Aplicación pública de Entra, MSAL, permiso delegado Graph `Mail.ReadWrite` y acceso offline. Delta de INBOX por carpeta, `Prefer: IdType="ImmutableId"` en cada petición. | No incluye `Mail.Send`. Los administradores pueden limitar el consentimiento. Respetar URLs de paginación y delta opacas, validando origen. Inicializar con ventana temporal y `$select`; filtro delta limitado a 5.000 mensajes, dividir o reconstruir la ventana si se alcanza el límite. |
| Yahoo | IMAP `imap.mail.yahoo.com:993`, TLS implícito, dirección completa y contraseña de aplicación si la cuenta permite generarla. SMTP futuro `smtp.mail.yahoo.com:465` con TLS o `:587` con STARTTLS obligatorio. | No pedir contraseña principal ni asumir que Yahoo concederá acceso OAuth a un cliente nuevo. Si no hay método oficial habilitado, informar la limitación. |
| Otros IMAP | Configuración explícita de host, puerto, usuario, TLS y mecanismo permitido. Descubrir capacidades tras autenticar. | Sin degradación a texto claro. OAuth requiere registro propio por proveedor. Para Google y Microsoft, usar rutas nativas por defecto; los tokens API y los de IMAP/SMTP tienen distintos permisos y destinatarios. |
| Proton Free | Acceso al webmail oficial mediante navegador externo. | Sin importación, búsqueda conjunta ni alertas. Bridge necesita un plan compatible de pago. Si se agrega más adelante, usar credenciales locales de Bridge y validar su certificado de forma específica. |

**Condiciones externas.** El registro de cada aplicación OAuth se hace una vez bajo control del titular. Requiere acceso interactivo a las consolas; nunca pedir claves en chat. Google en modo externo *Testing* normalmente emite refresh tokens de siete días para correo. Para uso estable hay que evaluar el estado de producción, excepción de uso personal, advertencias y tope de 100 usuarios de una app sin verificar con permisos restringidos. Cuentan las identidades Google autorizadas para el proyecto; las cuentas Yahoo o Microsoft no consumen ese cupo. El estado OAuth y la distribución del binario se administran por separado. Verificar requisitos vigentes antes de vincular masivamente.

**Sesiones.** Código de autorización con PKCE S256, `state` de un solo uso, callback de loopback temporal y navegador externo. Comprobar la identidad estable y permisos obtenidos. Un único refresco simultáneo por cuenta; guardar el nuevo token de forma segura antes de retirar el viejo. Conservar el anterior si el proveedor no devuelve reemplazo. Errores de red, 429, llavero bloqueado y servidor caído no eliminan acceso. Si el proveedor confirma revocación, vencimiento irreversible o interacción obligatoria, pausar la cuenta y mostrar una acción, sin abrir ventanas en bucle. La permanencia también depende de cambios de contraseña, inactividad, MFA y políticas administrativas.

## Actualización de hasta 100 buzones

- Objetivo inicial: una revisión cada 240 s por INBOX. Repartir los vencimientos; a 100 cuentas, una salida cada 2,4 s en promedio. Al reanudar, descartar rondas vencidas y hacer una sola puesta al día por cuenta. Arranque gradual; priorizar la cuenta visible.
- Empezar con 6 trabajos simultáneos de sincronización, máximo 3 por proveedor y 1 por cuenta. Hasta 2 operaciones interactivas adicionales respetando los topes de proveedor y cuenta. Una búsqueda amplia comparte ese presupuesto y puede cancelarse. No encolar trabajo repetido si la cuenta ya está ocupada.
- Conservar HTTP por origen con tokens por petición, sin cookies compartidas. Para IMAP distinguir trabajos activos y sesiones abiertas: reutilizar sesiones de cuentas activas con tope inicial de 12, expiración y expulsión por inactividad. No asumir que LRU mejora un barrido circular de 100 cuentas: medir reconexiones y usar afinidad para un subconjunto estable. Comparar con IDLE acotado si IMAP predomina. Nunca compartir una conexión autenticada entre cuentas.
- IMAP: clave por cuenta, carpeta, UIDVALIDITY y UID. Estado incremental con UIDNEXT y último UID procesado, CONDSTORE/QRESYNC si existen, más reconciliación de flags y bajas de la ventana cuando falten extensiones. No confiar en el contador de mensajes para detectar sustituciones. Paginación limitada también al iniciar. Recuperar MIME por secciones y `PEEK`.
- Aplicar cambios y avanzar el cursor de forma atómica; si hay varias páginas, persistir continuación recuperable y hacer los cambios idempotentes. Guardar intención antes de mover. Si se desconoce el resultado, reconciliar antes de repetir. Las acciones destructivas se mantienen deshabilitadas hasta completar pruebas. No implementar eliminación permanente en v1.
- Errores transitorios: plazos, espera exponencial aleatorizada, `Retry-After`, aislamiento y antigüedad visible por cuenta. Si el proveedor no da capacidad, avisar del atraso, sin acumular rondas ni aumentar conexiones indefinidamente.

## Disco, privacidad y presentación

Guardar por defecto cabeceras acotadas y metadatos, con límite inicial de **128 MiB** para la proyección de mensajes, WAL y temporales controlados. Medir el tamaño real y reducir ventanas por antigüedad con reparto por cuenta. Reservar margen para checkpoint y operaciones pendientes. El límite de filas por sí solo no protege ante cabeceras enormes. Limitar longitudes y tamaño previo a decodificación. Si falta espacio, pausar nuevas descargas y conservar cursores e intenciones pendientes.

Los asuntos y remitentes son información privada. Para datos reales, carpeta de perfil exclusiva del usuario, permisos mínimos y evaluar SQLite cifrada con clave del llavero antes del piloto. El laboratorio usa SQLite sin cifrar con datos ficticios. No guardar cuerpos en disco por defecto. Adjuntos en streaming al destino elegido; mostrar tamaño, comprobar archivos parciales, rutas y espacio disponible. Las descargas guardadas por el usuario quedan fuera del presupuesto de caché.

El visor proyectará un subconjunto de HTML a controles de texto mediante un parser mantenido, con límites de tamaño, profundidad y cantidad de nodos. Bloquear scripts, estilos externos, imágenes remotas y navegación automática. Ofrecer texto cuando no pueda representarse. Búsqueda local inmediata por cabeceras y búsqueda histórica explícita por cuenta y carpeta usando Gmail `q`, Graph o IMAP SEARCH por intervalos. Indicar alcance, progreso, cancelación y resultados parciales; los proveedores tienen semánticas distintas. Al desvincular, cancelar trabajo y limpiar secretos, caché y estado local sin borrar mensajes del servidor.

## Fuentes principales

- Google: [OAuth de escritorio](https://developers.google.com/identity/protocols/oauth2/native-app), [caducidad](https://developers.google.com/identity/protocols/oauth2#expiration), [estados y límites](https://developers.google.com/identity/protocols/oauth2/production-readiness/overview), [alcances](https://developers.google.com/workspace/gmail/api/auth/scopes), [cambios](https://developers.google.com/workspace/gmail/api/guides/sync), [sondeo recomendado para escritorio](https://developers.google.com/workspace/gmail/api/guides/push).
- Microsoft: [permisos](https://learn.microsoft.com/en-us/graph/permissions-reference), [delta por carpeta](https://learn.microsoft.com/en-us/graph/delta-query-messages), [IDs](https://learn.microsoft.com/en-us/graph/outlook-immutable-id), [cuotas](https://learn.microsoft.com/en-us/graph/throttling), [OAuth para IMAP y SMTP](https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth).
- [Yahoo IMAP](https://help.yahoo.com/kb/imap%C2%A0server-settings-sln4075.html), [contraseña de aplicación](https://help.yahoo.com/kb/generate-create-app-password-sln15241.html), [Proton Mail Bridge](https://proton.me/support/imap-smtp-and-pop3-setup), [IMAP](https://www.rfc-editor.org/rfc/rfc9051), [MOVE](https://www.rfc-editor.org/rfc/rfc6851).
