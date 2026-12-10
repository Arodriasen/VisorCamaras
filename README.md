# Visor de cámaras

App de escritorio para Windows (WPF, .NET 10) para ver en el PC las cámaras **Tapo** de casa: vídeo en directo por
**RTSP**, moverlas por **ONVIF** y poner o quitar el **modo privacidad**. Probada con la **Tapo C200**. No hace falta la
app del móvil, ni emuladores, ni tener VLC instalado: el motor de VLC (LibVLC) va dentro.

## Instalarla

Hace falta Windows 10 u 11 de 64 bits con el [runtime de escritorio de .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0).
Para compilarla, el SDK de .NET 10:

```powershell
dotnet publish src\VisorCamaras.App\VisorCamaras.App.csproj -c Release -r win-x64 --self-contained false -o publish
```

El ejecutable queda en `publish\VisorCamaras.exe`.

## Usarla

Primero, en la **app Tapo del móvil**, crea la cuenta de la cámara: Cámara → ⚙️ Ajustes → **Ajustes avanzados →
Cuenta de la cámara**, con un usuario y una contraseña (no son los de la cuenta TP-Link).

Luego, en el Visor:

1. **Añadir** → **Buscar**: salen las cámaras de tu red con su modelo. Elige una y se rellena la IP. Si no aparece,
   escribe la IP a mano (app Tapo → Ajustes → Información del dispositivo).
2. Usuario y contraseña de la cuenta de la cámara → **Probar** (dice si la cámara responde) → **Guardar**.
3. Para el **modo privacidad**, la primera vez que pulses el botón del ojo te pedirá la contraseña de tu **cuenta
   TP-Link** (la de la app del móvil).

Conviene **reservar la IP de la cámara en el router**, aunque si cambia la app la vuelve a encontrar sola.

## Qué cámaras sirven

- **Sí:** las Tapo **enchufadas a la corriente** (C100, C110, C120, C200, C210, C220, C310, C320WS, C500, C510W…).
  Las que giran (C2xx, C5xx) se pueden mover; en las fijas no salen las flechas.
- **No:** las de batería y los timbres (C400, C420, C425, D230…), porque no dan vídeo RTSP. Solo algunos timbres
  (D225, D235) lo dan cableados y en modo «siempre encendido». Tampoco las que van a través del hub H200.
- Solo se ha probado con una **C200**. Las demás deberían funcionar porque usan el mismo RTSP y ONVIF. El modo
  privacidad depende del firmware (ver más abajo), y TP-Link puede cambiarlo con las actualizaciones.

## Qué hace

- Lista de cámaras a la izquierda (se puede ocultar), con el **modelo** y la IP de cada una, y vídeo en directo con
  poco retraso (≈ 0,4 s de margen).
- **HD / SD**: `stream1` (1080p) o `stream2` (más ligera, por si la wifi va justa). Se recuerda por cámara.
- **Reconexión sola** si se corta la emisión o la imagen se queda congelada (a los 2, 5, 10 y luego cada 20 s), con un
  mensaje que dice qué revisar (no responde / no se encuentra / responde pero no da vídeo → usuario, contraseña o modo
  privacidad).
- **Foto** de lo que se ve → `Imágenes\VisorCamaras`.
- **Sonido** del micrófono de la cámara (empieza silenciado).
- **Siempre encima** y **pantalla completa** (botón, F11 o doble clic; Esc para salir).
- **Mosaico** (con dos o más cámaras): el botón ▦ de la barra enseña todas a la vez, en una cuadrícula que se reparte
  sola (2 → dos en fila, 3-4 → 2×2, 5-9 → 3×3…). Cada casilla va en calidad SD y sin sonido, para no cargar la wifi,
  con su nombre, su punto de estado y el aviso de modo privacidad si lo tiene. Pulsa una para verla en grande; elegir
  una cámara en la lista también sale del mosaico. Se recuerda si lo dejaste puesto.
- **Barra del vídeo**: grupos separados (cámara: ojo + HD/SD · sonido y fotos · flechas) y la vista (mosaico, fijar,
  pantalla completa); en el mosaico y sin cámara solo quedan los de la vista. El ámbar es solo para el modo privacidad; los
  interruptores activados llevan un círculo claro. Junto al nombre, un punto de estado (rojo en directo, ámbar
  privacidad, gris conectando o sin conexión), que también sale en la cámara elegida de la lista.
- **Buscar cámaras** al añadir: WS-Discovery de ONVIF (las Tapo contestan con su modelo) y, por si alguna no contesta,
  aparatos con los puertos 554 y 2020 abiertos. Las que ya están en la lista salen marcadas.
- **Si la cámara cambia de IP, la busca sola.** Cuando el vídeo se ve, apunta la **MAC** de la cámara (no cambia
  nunca). Si un día no responde en su IP, recorre la red de casa (≈ 2 s en una /24), la reconoce por la MAC, guarda la
  IP nueva y se reconecta, con un aviso. Busca al primer fallo y luego cada 5 intentos. Sin MAC conocida solo se fía
  si hay un único aparato con el puerto 554 abierto.
- **Modelo y si gira**: con el vídeo en marcha se le pregunta una vez a la cámara por ONVIF
  (`GetDeviceInformation` y `GetNodes`) y se guarda. Si no contesta, se vuelve a preguntar la próxima vez.
- **Mover la cámara** (solo en las que giran): flechas encima del vídeo (gira mientras se mantiene pulsado) o flechas
  del teclado (fuera de la lista de cámaras). El botón ✥ de la barra las enseña u oculta. Va por **ONVIF** (puerto
  2020, misma cuenta de la cámara): `ContinuousMove` + `Stop`, y si la cámara no admite el giro continuo, a pasos
  (`RelativeMove`). La hora se pide antes a la cámara (`GetSystemDateAndTime`) porque la clave WS-Security lleva la hora.
- **Modo privacidad**: botón del ojo en la barra (y «Encender la cámara» encima del vídeo cuando está puesto). La
  contraseña de la cuenta TP-Link se guarda cifrada (se cambia con clic derecho en el ojo). Si la cámara no la acepta,
  se borra y se avisa de cuántos intentos quedan antes del bloqueo; nunca se reintenta sola.

Lo que **no** hace: hablar por la cámara, grabar, ni ver las cámaras fuera de casa (para eso haría falta una VPN; no
abras el puerto 554 en el router).

### Modo privacidad: cómo funciona por dentro

No va por ONVIF: es la conexión propia de Tapo, HTTPS al puerto 443 de la cámara (con un certificado hecho por la
propia cámara, que se acepta solo para ella), usuario `admin` y la contraseña de la cuenta TP-Link. Hay tres accesos
según el firmware, y primero se pregunta cuál, como hace pytapo:

- `login` / `discover` contesta `tpap.pake: [2]` si tiene el **nuevo**, o -40413 con `encrypt_type: ["3"]` si tiene
  el **anterior**.
- Si no lo dice, un `encrypt_type 3` sin contraseña da -40211 (solo el nuevo), -40413 (el anterior) u otra cosa (el
  **antiguo**).

Ninguna de las dos preguntas lleva contraseña, así que no gastan intentos. La respuesta se recuerda por IP. La C200 de
prueba usa el acceso nuevo.

**Acceso nuevo, SPAKE2+** (llamado TPAP en pytapo):

1. `login` / `pake_register` (usuario `admin`; si da -40209, `md5("admin")`): la cámara da sal, iteraciones, su azar y
   su punto Y. Algunas (por ejemplo C200 de hardware 5) piden además `extra_crypt` `password_shadow`: con
   `passwd_id` 5 la credencial pasa por SHA-256-crypt de Unix (`$5$`, con el prefijo que da la cámara;
   `Sha256Crypt.cs`, comprobado con OpenSSL) y con 2 por SHA-1. En esas se prueba la credencial MD5 y, si no vale, la
   SHA-256, y se recuerda cuál era.
2. Credencial = MD5 en hex minúsculas de la contraseña de la cuenta → PBKDF2-SHA256 (80 bytes) → w0, w1. P-256 hecho a
   mano con BigInteger (`P256.cs`; los tests lo comparan con la criptografía de Windows). Transcript con largos de 8
   bytes little-endian, HKDF (sal = 32 ceros) para las claves de confirmación y la compartida.
3. `pake_share` → `stok`, `start_seq`, `dev_confirm` (se comprueba). Las órdenes van a `/stok=…/ds` cifradas con
   AES-128-CCM: `seq (4 bytes) ‖ cifrado ‖ etiqueta (16)`, nonce = 8 bytes de la clave de sesión + seq.

**Acceso anterior** (`encrypt_type 3`):

1. `login` con un `cnonce` (16 hex): la cámara da `nonce` y `device_confirm` = SHA256(cnonce + resumen + nonce) +
   nonce + cnonce, con resumen = SHA-256 o MD5 (hex mayúsculas) de la contraseña.
2. Esa confirmación se comprueba en la app, así que **una contraseña mala no gasta intentos**.
3. Luego `digest_passwd` → `stok` y `start_seq`. Claves `lsk`/`ivb` = SHA256(«lsk»/«ivb» + cnonce + nonce +
   SHA256(cnonce + resumen + nonce))[:16].
4. Las órdenes van en `securePassthrough`, cifradas con AES-128-CBC (PKCS#7), con las cabeceras `Seq` y `Tapo_tag` =
   SHA256(SHA256(resumen + cnonce) + cuerpo + seq).

**Acceso antiguo**: `login` con `hashed: true` y el MD5 (mayúsculas) de la contraseña → `stok`; las órdenes van sin
cifrar (dentro de HTTPS).

En los tres, las órdenes van dentro de `multipleRequest`:

- `getLensMaskConfig` `{"lens_mask":{"name":["lens_mask_info"]}}`
- `setLensMaskConfig` `{"lens_mask":{"lens_mask_info":{"enabled":"on"|"off"}}}`

El JSON se escribe sin escapar caracteres: si el «+» del base64 va como `+`, la cámara contesta -40210.

Fuentes: la especificación abierta [freeKC/tapo-v4-protocol](https://github.com/freeKC/tapo-v4-protocol) (MIT) y
[pytapo](https://github.com/JurajNyiri/pytapo) (TPAP y los accesos anterior y antiguo). Los tests usan cámaras
simuladas con el lado de la cámara de cada acceso. **Con cámara real solo se ha probado el acceso nuevo (C200)**;
el anterior, el antiguo y `extra_crypt` están hechos según pytapo y sin probar con una cámara que los use.

### Tapo C200 y ONVIF: lo que se ha visto

- Lecturas OK con la cuenta de la cámara:
  - `GetProfiles` (token `profile_1`).
  - `GetNodes`: admite giro continuo, relativo y absoluto, en espacios genéricos de -1 a 1.
  - `GetStatus`.
  - `GetDeviceInformation`: modelo «Tapo C200».
- A WS-Discovery contesta con `onvif://www.onvif.org/hardware/C200` y su dirección `http://<ip>:2020/onvif/device_service`.
- Con el **modo privacidad** puesto, todas las órdenes de movimiento (`ContinuousMove`, `RelativeMove`, `Stop`)
  devuelven **500 sin cuerpo**, y la posición es `y = -1` (lente abajo del todo). La app lo explica al intentar moverla.

## Datos

Nada sale de tu red: la app solo habla con las cámaras.

- Configuración: `%AppData%\VisorCamaras\config.json`. Guarda las cámaras (con su MAC, modelo y si giran) y los
  ajustes.
- Las dos contraseñas (la de la cuenta de la cámara y la de la cuenta TP-Link) van **cifradas con DPAPI**. Solo tu
  usuario de Windows en ese PC puede leerlas; si copias el archivo a otro PC, hay que volver a ponerlas.
- Errores inesperados: `%LocalAppData%\VisorCamaras\errores.log`.
- Diagnóstico del modo privacidad: `%LocalAppData%\VisorCamaras\tapo.log`. Guarda los pasos y los códigos de la
  cámara, nunca contraseñas ni claves.
- Para pruebas, la variable `VISORCAMARAS_CONFIG` usa otro archivo de configuración.

## Proyecto

Capas DDD:

- **`Domain`**: la cámara (validación, dirección RTSP, MAC, modelo).
- **`Application`**: gestor de cámaras y ajustes, `LocalizadorCamaras` (la busca por MAC) e interfaces.
- **`Infrastructure`**:
  - `AlmacenJson` (JSON + DPAPI).
  - Comprobación TCP.
  - `ExploradorRed` (barrido de la red + ARP).
  - `BuscadorCamaras` (WS-Discovery).
  - `MotorOnvif` (mover, modelo y si gira).
  - `Tapo/` (`ClienteTapo`, `Spake2Plus`, `P256`, `Sha256Crypt`).
- **`App`**: WPF, MaterialDesign, LibVLCSharp.
- **`tests`**: xUnit.

```powershell
dotnet test    # 57 tests, incluido el de iconos de MaterialDesign
```

Del motor de VLC solo se copia la versión de 64 bits y sin las partes que una cámara no usa (≈ 100 MB en total).
Lo que va encima del vídeo tiene que estar dentro del `VideoView` (el vídeo es una ventana nativa y tapa lo demás).

## Versiones

- **1.4**: mosaico para ver todas las cámaras a la vez.
- **1.3**: preparada para todas las Tapo enchufadas: buscar cámaras en la red, modelo y si gira (sin flechas en las
  fijas), y modo privacidad con los tres accesos de Tapo.
- **1.2**: modo privacidad (acceso nuevo, SPAKE2+) y repaso visual de la barra y la lista.
- **1.1**: busca la cámara por su MAC si cambia de IP; mover la cámara por ONVIF.
- **1.0**: vídeo en directo, HD/SD, reconexión, fotos, sonido, pantalla completa.

## Licencia

[PolyForm Noncommercial 1.0.0](LICENSE.md): puedes usar, estudiar, modificar y compartir este código para fines **no
comerciales** (uso personal, estudio, aficiones, o en organizaciones sin ánimo de lucro, educativas o públicas),
manteniendo el aviso de copyright. **No se permite usarlo para ganar dinero** (venderlo, cobrar por él o usarlo en un
producto o servicio comercial). Para un uso comercial, pide permiso al autor.

Algunas partes del acceso a las Tapo están adaptadas de proyectos con licencia MIT y siguen bajo ella: ver
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
