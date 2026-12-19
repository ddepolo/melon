# Servidor de sincronización de Melon

API en PHP puro (sin framework ni Composer) que guarda las sesiones de cada cuenta **cifradas de punta a punta**: el servidor no puede leer sesiones, contraseñas ni hosts. Sólo ve el mail, una clave de acceso derivada y blobs cifrados.

- **Requisitos:** PHP 8.1 o más nuevo con PDO MySQL (y OpenSSL para el mail), y MySQL o MariaDB. HTTPS.
- **Dirección:** la que elijas, por ejemplo `https://ejemplo.com/melon/`. Melon no trae ninguna: cada usuario la escribe en Cuenta → Servidor (o la trae el `defaults.json` de quien distribuye Melon; ver el README principal).

## Instalación

Sirve cualquier hosting con PHP y MySQL (un panel como aaPanel, cPanel o Plesk, o un servidor propio con nginx o Apache).

1. **Archivos:** subí el *contenido* de `server/public/` a una carpeta `melon` dentro del sitio. Tienen que quedar `api.php`, `reset.php`, `index.php`, `config.sample.php` y la carpeta `lib/`.
2. **Base de datos:** creá la base `melon` con su propio usuario (desde el panel o con `CREATE DATABASE`) e importá `server/schema.sql` (con phpMyAdmin o `mysql melon < schema.sql`).
3. **Configuración:** copiá `config.sample.php` como `config.php` y completá. Conviene ponerlo **una carpeta más arriba** que `api.php`, fuera de lo que publica la web (Melon lo busca primero ahí); si no, junto a `api.php`.
   - `db_dsn`, `db_user` y `db_pass` de la base del paso 2;
   - `secret`: un texto al azar de 32 caracteres o más. Se genera con `php -r "echo bin2hex(random_bytes(32));"`. Con el de ejemplo la API no arranca;
   - `base_url`: la dirección pública de la carpeta, por ejemplo `https://ejemplo.com/melon`;
   - `smtp`: la casilla desde la que salen los mails (código de confirmación y "olvidé mi contraseña"), por SMTP con PHPMailer;
   - `allowed_emails`: **si el servidor es sólo para vos o tu equipo**, los mails o dominios (`'@empresa.com'`) que pueden crear cuenta. Vacío deja crear cuentas a cualquiera que conozca la dirección;
   - `max_items` (por defecto 20000) y `max_bytes` (por defecto 50 MB): elementos y espacio por cuenta. Los elementos borrados también cuentan hasta que se purgan, a los `tombstone_days` días (por defecto 90).
   - `token_days` (por defecto 180): días sin sincronizar después de los que una PC tiene que volver a iniciar sesión.
4. **Versión de PHP:** el sitio tiene que usar PHP 8.1 o más nuevo. Si el panel restringe `open_basedir`, la carpeta `melon` tiene que estar dentro de lo permitido.
5. **Probar:**
   - Abrir `https://ejemplo.com/melon/api.php?a=me` en el navegador tiene que responder `{"ok":false,"error":"method",…}`. Eso significa que la API funciona y que por GET no se usa.
   - Después, en Melon: abajo a la derecha **Cuenta → Crear cuenta**.

## Seguridad

- **`config.php`** tiene la contraseña de la base y la del SMTP. Si se pide por la web no muestra nada, porque sólo devuelve un array, pero si PHP dejara de ejecutarse se bajaría como texto: por eso conviene fuera de la carpeta pública. No lo subas a ningún repo; ya está en `.gitignore`.
- **HTTPS obligatorio:** Melon sólo acepta `http://` para un servidor en la misma PC (pruebas).
- **`lib/`:** sus archivos responden 404 si se los pide directo.
- **Límites de intentos:**

  | Qué | Límite |
  |---|---|
  | Login | 10 por mail desde una misma IP y 30 por IP, cada 15 minutos; 100 por mail por hora desde todas las IPs |
  | Cambiar la contraseña y borrar la cuenta | 10 por cuenta cada 15 minutos |
  | Recuperación | 3 por mail y 10 por IP, por hora |
  | Código para crear cuenta | 5 por mail y 10 por IP, por hora |
  | Crear cuenta | 20 por IP por hora; 5 intentos por código |

  Los límites por IP usan `REMOTE_ADDR`. Detrás de un proxy (Cloudflare, un nginx delante) todos los pedidos llegan con la IP del proxy: configurá el servidor web para que pase la IP real (`real_ip_header` en nginx, `mod_remoteip` en Apache), o los límites se comparten entre todos.
- **No revela qué mails tienen cuenta:** `prelogin` da una sal falsa estable, el login tarda lo mismo con o sin cuenta, y "olvidé mi contraseña" responde antes de mandar el mail. Si los mails de recuperación no llegan, el error queda en el log de PHP.
- **Sin errores en las respuestas:** van al log de PHP, nunca al cliente.
- **Tokens de sesión:** se guarda sólo su hash. Vencen si la PC no sincroniza en `token_days` días. Cambiar la contraseña cierra las otras PCs, y resetearla por mail las cierra todas.
- **Link de recuperación:** vence en 1 hora y va después de `#`, así que no queda en los logs del servidor. Usarlo, o cambiar la contraseña, invalida los demás links pendientes y destraba el login si alguien lo había bloqueado con intentos fallidos.
- **Llave de los datos:** con un token solo no se puede reemplazar ni borrar nada; `set_key` funciona únicamente cuando la llave quedó pendiente después de un reseteo por mail.
- **Quien controla tu mail controla la cuenta:** con el link de recuperación puede poner otra contraseña y borrar los datos guardados (no leerlos: siguen cifrados con la llave que sólo tienen tus PCs).

## Cómo funciona el cifrado

1. Melon (o `reset.php` en el navegador) deriva de la contraseña una clave maestra, con PBKDF2-SHA256, 600.000 iteraciones y una sal por usuario.
2. De la clave maestra salen dos claves:
   - la **de acceso**, que va al servidor y se guarda con `password_hash`;
   - la **de cifrado**, que nunca sale de la PC.
3. Los datos se cifran con una **llave al azar**. En el servidor queda esa llave cifrada con la clave de cifrado (`wrapped_key`).
4. Cada sesión, carpeta o host es un ítem cifrado con AES-256-GCM, con su id como dato asociado.

**Contraseña olvidada:**
1. El link del mail pone una contraseña nueva, pero no puede descifrar los datos: `wrapped_key` queda vacío.
2. La próxima vez que una PC que ya tenía la cuenta abierta inicia sesión, vuelve a cifrar la llave (que guarda localmente con DPAPI) con la contraseña nueva.
3. Si no queda ninguna PC con la llave, se empieza de cero subiendo las sesiones de una PC.

## API

`POST api.php?a=<acción>` con JSON. Autenticación con `Authorization: Bearer <token>` o `X-Melon-Token: <token>`; el segundo existe porque algunos nginx/PHP-FPM no pasan `Authorization`.

| Acción | Para qué |
|---|---|
| `prelogin` | sal e iteraciones del mail (para mails sin cuenta da una sal falsa, así no se puede saber quién tiene cuenta) |
| `register_code` | manda al mail un código de 6 dígitos para crear la cuenta (vence en 15 min). Si el mail ya tiene cuenta, manda un aviso en vez del código, con la misma respuesta (no revela quién tiene cuenta) |
| `register` | crea la cuenta: pide el `code` del mail (máximo 5 intentos por código). Sin `code` responde `need_code` |
| `login`, `logout`, `me` | sesiones |
| `sync` | `{since, changes:[{id, data, deleted}]}` → `{rev, items}`: sube cambios y trae los de otras PCs |
| `set_key` | volver a cifrar la llave después de un reseteo por mail |
| `change_password`, `forgot`, `reset`, `delete_account` | contraseña y baja |

Está pensada para que una futura versión web use la misma API: `cors_origin` en `config.php` habilita otro dominio, y el cifrado se hace igual con WebCrypto, como en `reset.php`.

## Actualizar el servidor

Subí el contenido nuevo de `public/` encima del anterior (`config.php` no se toca). Si una versión necesita cambiar la base de datos, trae un archivo en `server/migrations/` para ejecutar una vez (phpMyAdmin → base `melon` → SQL, o `mysql melon < archivo.sql`) y lo avisan las notas de esa versión. Una instalación nueva no lo necesita: `schema.sql` ya está al día.

## Pruebas en la PC (sin MySQL)

```bash
MELON_CONFIG=server/tests/config.test.php php -d extension=pdo_sqlite -S 127.0.0.1:8765 -t server/public
php -d extension=pdo_sqlite server/tests/api_test.php
```

Hay una prueba de punta a punta del cliente en `tests/Melon.SyncTests`. Simula varias PCs, cada una con su propio `MELON_DATA_DIR`.

## Actualizaciones de Melon

Las versiones se publican como archivos estáticos en `updates/`, dentro de esta misma carpeta (por ejemplo `https://ejemplo.com/melon/updates/`). Esos archivos los genera `tools/Melon.Publish` en `publish/updates/`:

| Archivo | Para qué |
|---|---|
| `Melon-x.y.z-win-x64.zip` | la versión |
| `Melon-win-x64.zip` | link fijo para instalar en PCs nuevas |
| `latest.json` | anuncia la versión; va firmado. **Subirlo al final** |

No hace falta configurar nada en el servidor: nginx los sirve tal cual. `latest.json` lleva la firma, así que el servidor no puede cambiar una versión sin que Melon lo detecte.
