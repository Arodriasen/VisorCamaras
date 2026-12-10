# Visor de cámaras

App de escritorio (WPF, .NET 10) para ver en el PC las cámaras IP de casa que emiten por **RTSP**, pensada para las
cámaras **Tapo** (probada con la C200). No hace falta la app del móvil, ni emuladores, ni tener VLC instalado: el motor de VLC (LibVLC) va dentro.

## Usarla

Ejecutable: `publish\VisorCamaras.exe` (necesita el runtime de escritorio de .NET 10, que ya está en este PC).

Primero, en la **app Tapo del móvil**:

1. Cámara → ⚙️ Ajustes → **Ajustes avanzados → Cuenta de la cámara**: crea un usuario y una contraseña (no son los de
   la cuenta TP-Link).
2. Ajustes → **Información del dispositivo**: apunta la **dirección IP**. Conviene reservarla en el router para que
   no cambie.

Luego, en el Visor: **Añadir** → nombre, IP, usuario y contraseña → **Probar** (dice si la cámara responde) → **Guardar**.

## Qué hace

- Lista de cámaras a la izquierda (se puede ocultar) y vídeo en directo, con poco retraso (≈ 0,4 s de margen).
- **HD / SD**: `stream1` (1080p) o `stream2` (más ligera, por si la wifi va justa). Se recuerda por cámara.
- **Reconexión sola** si se corta la emisión o la imagen se queda congelada (a los 2, 5, 10 y luego cada 20 s), con un
  mensaje que dice qué revisar (no responde / no se encuentra / responde pero no da vídeo → usuario, contraseña o modo
  privacidad).
- **Foto** de lo que se ve → `Imágenes\VisorCamaras`.
- **Sonido** del micrófono de la cámara (empieza silenciado).
- **Siempre encima** y **pantalla completa** (botón, F11 o doble clic; Esc para salir).
- **Barra del vídeo** (v1.2): grupos separados (cámara: ojo + HD/SD · sonido y fotos · flechas) y la ventana (fijar, pantalla completa); sin cámara solo quedan los de la ventana. El ámbar es solo para el modo privacidad; los interruptores activados llevan un círculo claro. Junto al nombre, punto de estado (rojo en directo, ámbar privacidad, gris conectando/sin conexión), que también sale en la cámara elegida de la lista.
- **Si la cámara cambia de IP, la busca sola** (v1.1). Cuando el vídeo se ve, apunta la **MAC** de la cámara (no cambia
  nunca). Si un día no responde en su IP, recorre la red de casa (≈ 2 s en una /24), la reconoce por la MAC, guarda la IP
  nueva y se reconecta, con un aviso. Busca al primer fallo y luego cada 5 intentos. Sin MAC conocida solo se fía si
  hay un único aparato con el puerto 554 abierto. Aun así, conviene **reservar la IP en el router**.
- **Mover la cámara** (v1.1): flechas encima del vídeo (se gira mientras se mantiene pulsado) o flechas del teclado
  (fuera de la lista de cámaras). El botón ✥ de la barra las enseña u oculta. Va por **ONVIF** (puerto 2020, misma
  cuenta de la cámara): `ContinuousMove` + `Stop`, y si la cámara no admite el giro continuo, a pasos (`RelativeMove`).
  La hora se pide antes a la cámara (`GetSystemDateAndTime`) porque la clave WS-Security lleva la hora.
- **Modo privacidad** (v1.2): botón del ojo en la barra (y «Quitar modo privacidad» encima del vídeo cuando está
  puesto). La primera vez pide la **contraseña de la cuenta TP-Link** (la de la app del móvil), que se guarda cifrada
  con DPAPI. Si la cámara no la acepta, se borra y se avisa de cuántos intentos quedan antes del bloqueo. No se
  reintenta sola.
- **Otras Tapo** (v1.3): pensada para todas las Tapo **enchufadas a la corriente** (C100, C110, C200, C210, C220, C310,
  C320WS, C500, C510W…). Las de batería y timbres (C400, C420, C425, D230…) no dan vídeo RTSP, y las que van por el hub
  H200 no se pueden ver directamente.
  - **Buscar cámaras**: en «Añadir», el botón **Buscar** encuentra las cámaras de la red (WS-Discovery de ONVIF, y por
    si alguna no contesta, aparatos con los puertos 554 y 2020 abiertos) con su modelo; al elegir una se rellena la IP.
  - **Modelo y si gira**: con el vídeo en marcha se le pregunta una vez por ONVIF (`GetDeviceInformation` y `GetNodes`) y
    se guarda. La lista enseña el modelo junto a la IP, y en las cámaras fijas desaparecen las flechas y su botón.
  - **Modo privacidad con cualquier firmware**: antes de entrar se pregunta a la cámara qué acceso usa (sin contraseña,
    no gasta intentos) y se usa el que toque: el nuevo (SPAKE2+, también con `extra_crypt`), el anterior
    (`encrypt_type 3`) o el antiguo (MD5). Ver abajo.

### Modo privacidad: cómo funciona por dentro

No va por ONVIF: es la conexión propia de Tapo, HTTPS al puerto 443 de la cámara (certificado hecho por la cámara, se
acepta solo para ella). Hay tres accesos según el firmware, y primero se pregunta cuál (como pytapo): `login` /
`discover` contesta `tpap.pake: [2]` si tiene el **nuevo**, o -40413 con `encrypt_type: ["3"]` si tiene el **anterior**;
si no dice nada, un `encrypt_type 3` sin contraseña da -40211 (solo el nuevo), -40413 (el anterior) u otra cosa (el
**antiguo**). La C200 de casa usa el nuevo. Se recuerda por IP.

**Acceso nuevo, SPAKE2+** (llamado TPAP en pytapo):

1. `login` / `pake_register` (usuario `admin`; si da -40209, `md5("admin")`): la cámara da sal, iteraciones, su azar y
   su punto Y. Algunas (C200 de hardware 5) piden además `extra_crypt` `password_shadow`: con `passwd_id` 5 la
   credencial pasa por SHA-256-crypt de Unix (`$5$`, con el prefijo que da la cámara; `Sha256Crypt.cs`, comprobado con
   OpenSSL) y con 2 por SHA-1. En esas se prueba la credencial MD5 y, si no vale, la SHA-256, y se recuerda cuál era.
2. Credencial = MD5 en hex minúsculas de la contraseña de la cuenta → PBKDF2-SHA256 (80 bytes) → w0, w1. P-256 hecho a
   mano con BigInteger (`P256.cs`; los tests lo comparan con la criptografía de Windows). Transcript con largos de 8
   bytes little-endian, HKDF (sal = 32 ceros) para las claves de confirmación y la compartida.
3. `pake_share` → `stok`, `start_seq`, `dev_confirm` (se comprueba). Las órdenes van a `/stok=…/ds` cifradas con
   AES-128-CCM: `seq (4 bytes) ‖ cifrado ‖ etiqueta (16)`, nonce = 8 bytes de la clave de sesión + seq.
4. Órdenes dentro de `multipleRequest`: `getLensMaskConfig` `{"lens_mask":{"name":["lens_mask_info"]}}` y
   `setLensMaskConfig` `{"lens_mask":{"lens_mask_info":{"enabled":"on"|"off"}}}`.

**Acceso anterior** (`encrypt_type 3`): `login` con un `cnonce` (16 hex) → la cámara da `nonce` y `device_confirm` =
SHA256(cnonce + resumen + nonce) + nonce + cnonce, con resumen = SHA-256 o MD5 (hex mayúsculas) de la contraseña. Se
comprueba aquí, así que **una contraseña mala no gasta intentos**. Luego `digest_passwd` → `stok` y `start_seq`; claves
`lsk`/`ivb` = SHA256(«lsk»/«ivb» + cnonce + nonce + SHA256(cnonce + resumen + nonce))[:16]. Las órdenes van en
`securePassthrough` cifradas con AES-128-CBC (PKCS#7), con las cabeceras `Seq` y `Tapo_tag` = SHA256(SHA256(resumen +
cnonce) + cuerpo + seq).

**Acceso antiguo**: `login` con `hashed: true` y el MD5 (mayúsculas) de la contraseña → `stok`; las órdenes van sin
cifrar (dentro de HTTPS).

Fuentes: la especificación abierta [freeKC/tapo-v4-protocol](https://github.com/freeKC/tapo-v4-protocol) (MIT) y
[pytapo](https://github.com/JurajNyiri/pytapo) (TPAP y los accesos anterior y antiguo). Los tests usan cámaras
simuladas con el lado de la cámara de cada acceso. **Con cámara real solo se ha probado el acceso nuevo (la C200 de
casa)**; los otros dos y `extra_crypt` están hechos según pytapo y sin probar con una cámara que los use.

No habla por la cámara, y solo funciona en la red de casa (para verla desde fuera haría falta una VPN; no abrir el
puerto 554 en el router).

### Tapo C200 y ONVIF: lo que se ha visto (10-12-2026)

- Lecturas OK con la cuenta de la cámara: `GetProfiles` (token `profile_1`), `GetNodes` (admite giro continuo, relativo
  y absoluto en espacios genéricos de -1 a 1), `GetStatus`.
- Todas las órdenes de movimiento (`ContinuousMove`, `RelativeMove`, `Stop`) devolvían **500 sin cuerpo**, y la posición
  era `y = -1` (lente abajo del todo): era el **modo privacidad** (confirmado). Sin él, las flechas mueven bien.

## Datos

- Configuración: `%AppData%\VisorCamaras\config.json`. La contraseña va **cifrada con DPAPI** (solo tu usuario de
  Windows en este PC puede leerla; copiada a otro PC, esa cámara no se carga y hay que volver a ponerla).
- Errores inesperados: `%LocalAppData%\VisorCamaras\errores.log`.
- Para pruebas, la variable `VISORCAMARAS_CONFIG` usa otro archivo de configuración.

## Proyecto

Capas como el resto de apps: `Domain` (la cámara y su dirección RTSP), `Application` (gestor de cámaras y ajustes),
`Infrastructure` (JSON + DPAPI, comprobación TCP, `ExploradorRed` con ARP, `MotorOnvif`, `Tapo/ClienteTapo`), `App`
(WPF, MaterialDesign, LibVLCSharp) y `tests`.

```powershell
dotnet test                       # 56 tests, incluido el de iconos de MaterialDesign
dotnet publish src\VisorCamaras.App\VisorCamaras.App.csproj -c Release -r win-x64 --self-contained false -o publish
```

Del motor de VLC solo se copia la versión de 64 bits y sin las partes que una cámara no usa (≈ 100 MB en total).
Lo que va encima del vídeo tiene que estar dentro del `VideoView` (el vídeo es una ventana nativa y tapa lo demás).
