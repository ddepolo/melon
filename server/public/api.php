<?php
/*
 * API de sincronización de Melon.  POST api.php?a=<acción>  con cuerpo JSON.
 * Autenticación: "Authorization: Bearer <token>" (o "X-Melon-Token: <token>").
 *
 * Cifrado de punta a punta: el cliente deriva de la contraseña (PBKDF2-SHA256 + sal)
 *  - una clave de ACCESO, que es lo único que ve el servidor (y guarda con password_hash), y
 *  - una clave de CIFRADO, que nunca sale de la PC; con ella cifra la "llave de los datos"
 *    (wrapped_key), y con esa llave cifra cada ítem.
 * El servidor guarda y devuelve blobs cifrados; no puede leerlos.
 */
declare(strict_types=1);
define('MELON', 1);
ini_set('display_errors', '0'); // los errores van al log, nunca en la respuesta
require __DIR__ . '/lib/core.php';

set_exception_handler(function (Throwable $e) {
    error_log('melon api: ' . $e);
    fail(500, 'Error interno del servidor.', 'server_error');
});

$cors = config()['cors_origin'] ?? '';
if ($cors !== '') {
    header("Access-Control-Allow-Origin: $cors");
    header('Access-Control-Allow-Headers: Content-Type, Authorization, X-Melon-Token');
    header('Access-Control-Allow-Methods: POST, OPTIONS');
    if ($_SERVER['REQUEST_METHOD'] === 'OPTIONS') exit;
}
if ($_SERVER['REQUEST_METHOD'] !== 'POST') fail(405, 'Usar POST.', 'method');

$action = $_GET['a'] ?? '';
$actions = [
    'prelogin', 'register_code', 'register', 'login', 'logout', 'me', 'sync', 'set_key',
    'change_password', 'forgot', 'reset', 'delete_account',
];
if (!in_array($action, $actions, true)) fail(404, 'Acción desconocida.', 'not_found');
('act_' . $action)();

// ===================================================================== cuenta

/** Sal y parámetros de derivación para un mail. Para mails sin cuenta devuelve una sal falsa estable. */
function act_prelogin(): never
{
    $email = email_param();
    throttle('prelogin', client_ip(), 60, 600);
    $u = find_user($email);
    if ($u) respond(['ok' => true, 'salt' => $u['kdf_salt'], 'iterations' => (int)$u['kdf_iter']]);
    $fake = base64_encode(substr(hash_hmac('sha256', 'salt|' . $email, config()['secret'], true), 0, 16));
    respond(['ok' => true, 'salt' => $fake, 'iterations' => KDF_ITERATIONS]);
}

/**
 * Paso 1 del registro: manda un código de 6 dígitos al mail (vence en 15 minutos).
 * La cuenta recién se crea en act_register con el código correcto: así nadie puede registrar
 * un mail que no es suyo, y un mail mal escrito se nota en el momento.
 * Si el mail ya tiene cuenta no se manda código, sino un aviso a ese mail; la respuesta es
 * la misma en los dos casos, para no revelar qué mails tienen cuenta.
 */
function act_register_code(): never
{
    $email = email_param();
    throttle('regcode-ip', client_ip(), 10, 3600);
    throttle('regcode', $email, 5, 3600);
    if (!email_allowed($email)) fail(403, 'Este servidor no acepta cuentas nuevas con ese mail.', 'not_allowed');
    require_once __DIR__ . '/lib/mail.php';
    try {
        if (find_user($email)) {
            send_mail($email, 'Melon: ya tenés una cuenta',
                '<p>Alguien (seguramente vos) intentó crear una cuenta de Melon con este mail, pero ya tenés una.</p>'
                . '<p>Iniciá sesión con tu contraseña. Si no la recordás, usá «Olvidé mi contraseña» en Melon.</p>'
                . '<p>Si no fuiste vos, ignorá este mail: tu cuenta no cambió.</p>',
                "Alguien (seguramente vos) intentó crear una cuenta de Melon con este mail, pero ya tenés una.\n\n"
                . "Iniciá sesión con tu contraseña. Si no la recordás, usá «Olvidé mi contraseña» en Melon.\n\n"
                . "Si no fuiste vos, ignorá este mail: tu cuenta no cambió.");
            respond(['ok' => true]);
        }
        $code = str_pad((string)random_int(0, 999999), 6, '0', STR_PAD_LEFT);
        $db = db();
        $db->prepare('DELETE FROM email_codes WHERE email = ?')->execute([$email]);
        $db->prepare('INSERT INTO email_codes (email, code_hash, expires_at, attempts, created_at) VALUES (?, ?, ?, 0, ?)')
           ->execute([$email, code_hash($email, $code), gmdate('Y-m-d H:i:s', time() + 900), now()]);
        send_mail($email, "Melon: tu código es $code",
            "<p>Para crear tu cuenta de Melon, escribí este código en el programa:</p>"
            . "<p style=\"font-size:26px;letter-spacing:4px;font-weight:bold\">$code</p>"
            . "<p>Vence en 15 minutos. Si no lo pediste vos, ignorá este mail.</p>",
            "Para crear tu cuenta de Melon, escribí este código en el programa:\n\n    $code\n\n"
            . "Vence en 15 minutos. Si no lo pediste vos, ignorá este mail.");
    } catch (Throwable $e) {
        error_log('melon register_code mail: ' . $e->getMessage());
        fail(502, 'No se pudo enviar el mail desde el servidor. Revisá la configuración SMTP (config.php).', 'mail_failed');
    }
    respond(['ok' => true]);
}

function code_hash(string $email, string $code): string
{
    return hash_hmac('sha256', 'code|' . $email . '|' . $code, config()['secret']);
}

/** Comprueba el código del mail (máximo 5 intentos por código). Si es correcto, lo consume. */
function check_email_code(string $email, string $code): void
{
    if (!preg_match('/^\d{6}$/', $code)) fail(400, 'El código son 6 números.', 'bad_code');
    $db = db();
    $st = $db->prepare('SELECT * FROM email_codes WHERE email = ?');
    $st->execute([$email]);
    $row = $st->fetch();
    if (!$row || strtotime($row['expires_at'] . ' UTC') < time() || (int)$row['attempts'] >= 5) {
        if ($row) $db->prepare('DELETE FROM email_codes WHERE email = ?')->execute([$email]);
        fail(400, 'El código venció o se usó demasiadas veces. Pedí uno nuevo.', 'code_expired');
    }
    if (!hash_equals($row['code_hash'], code_hash($email, $code))) {
        $db->prepare('UPDATE email_codes SET attempts = attempts + 1 WHERE email = ?')->execute([$email]);
        $left = 4 - (int)$row['attempts'];
        fail(400, $left > 0 ? "El código no es correcto (te quedan $left intentos)." : 'El código no es correcto. Pedí uno nuevo.', 'bad_code');
    }
    $db->prepare('DELETE FROM email_codes WHERE email = ?')->execute([$email]);
}

/** Paso 2: crear la cuenta, con el código que llegó al mail. */
function act_register(): never
{
    $email = email_param();
    $auth = key_param('auth');
    $salt = salt_param();
    $iter = iterations_param();
    $wrapped = str_param('wrapped_key', 1000);
    $device = str_param('device', 100, false) ?? '';
    $code = str_param('code', 10, false);
    throttle('register', client_ip(), 20, 3600);
    if (!email_allowed($email)) fail(403, 'Este servidor no acepta cuentas nuevas con ese mail.', 'not_allowed');
    if ($code === null) fail(400, 'Para crear la cuenta hay que confirmar el mail. Actualizá Melon a la última versión.', 'need_code');
    // primero el código: sin un código válido (que nunca se manda a un mail con cuenta) no se revela si el mail existe
    check_email_code($email, trim($code));
    if (find_user($email)) fail(409, 'Ya existe una cuenta con ese mail. Iniciá sesión.', 'exists');

    $db = db();
    $db->prepare('INSERT INTO users (email, auth_hash, kdf_salt, kdf_iter, wrapped_key, rev, created_at, updated_at) VALUES (?, ?, ?, ?, ?, 0, ?, ?)')
       ->execute([$email, password_hash($auth, PASSWORD_DEFAULT), $salt, $iter, $wrapped, now(), now()]);
    $id = (int)$db->lastInsertId();
    respond(['ok' => true, 'user_id' => $id, 'token' => new_token($id, $device), 'rev' => 0]);
}

function act_login(): never
{
    $email = email_param();
    $auth = key_param('auth');
    $device = str_param('device', 100, false) ?? '';
    // Límites: por IP, por mail+IP (bajo) y por mail solo (alto, contra ataques desde muchas IPs).
    // Así alguien que sabe tu mail no puede dejarte sin poder entrar desde tu propia IP.
    throttle('login-ip', client_ip(), 30, 900);
    throttle('login', login_key($email), 10, 900);
    throttle('login-mail', $email, 100, 3600);

    $u = find_user($email);
    // Con o sin cuenta se hace el mismo trabajo, para que el tiempo de respuesta no revele qué mails existen.
    $ok = password_verify($auth, $u['auth_hash'] ?? dummy_hash());
    if (!$u || !$ok) fail(401, 'Mail o contraseña incorrectos.', 'bad_credentials');
    clear_login_attempts($email);
    if (password_needs_rehash($u['auth_hash'], PASSWORD_DEFAULT))
        db()->prepare('UPDATE users SET auth_hash = ? WHERE id = ?')->execute([password_hash($auth, PASSWORD_DEFAULT), $u['id']]);

    respond([
        'ok' => true,
        'user_id' => (int)$u['id'],
        'token' => new_token((int)$u['id'], $device),
        'wrapped_key' => $u['wrapped_key'], // null = se reseteó la contraseña por mail: hay que volver a cifrar la llave
        'rev' => (int)$u['rev'],
    ]);
}

/**
 * Hash de relleno para cuando el mail no tiene cuenta: verificarlo cuesta lo mismo que uno real.
 * Es fijo (no se calcula en cada pedido, que sería trabajo extra y también se notaría en el tiempo);
 * se le pone el mismo costo que usa PASSWORD_DEFAULT en esta versión de PHP.
 */
function dummy_hash(): string
{
    $tail = 'XQvZ0DIWPR83dt53HlkNx.IuBs4LxdzzfDyozcQCw3Xl3rxv6T2V.'; // sal + hash de un texto al azar
    for ($cost = 4; $cost <= 31; $cost++) {
        $h = sprintf('$2y$%02d$', $cost) . $tail;
        if (!password_needs_rehash($h, PASSWORD_DEFAULT)) return $h;
    }
    static $h2; // PASSWORD_DEFAULT dejó de ser bcrypt: calcularlo una vez por pedido
    return $h2 ??= password_hash(random_bytes(16), PASSWORD_DEFAULT);
}

function act_logout(): never
{
    $u = require_user();
    db()->prepare('DELETE FROM tokens WHERE token_hash = ?')->execute([$u['token_hash']]);
    respond(['ok' => true]);
}

function act_me(): never
{
    $u = require_user();
    $st = db()->prepare('SELECT device, created_at, last_used FROM tokens WHERE user_id = ? ORDER BY last_used DESC');
    $st->execute([$u['id']]);
    $items = db()->prepare('SELECT COUNT(*) FROM items WHERE user_id = ? AND deleted = 0');
    $items->execute([$u['id']]);
    respond([
        'ok' => true,
        'user_id' => (int)$u['id'],
        'email' => $u['email'],
        'rev' => (int)$u['rev'],
        'wrapped_key' => $u['wrapped_key'],
        'items' => (int)$items->fetchColumn(),
        'devices' => $st->fetchAll(),
    ]);
}

/**
 * Después de un reseteo por mail: la PC que todavía tiene la llave de los datos la vuelve
 * a cifrar con la contraseña nueva. Con wipe=true (ninguna PC tiene la llave) se borran
 * los datos del servidor y se empieza de cero con una llave nueva.
 */
function act_set_key(): never
{
    $u = require_user();
    $wrapped = str_param('wrapped_key', 1000);
    $wipe = (input()['wipe'] ?? false) === true;
    // Sólo con la llave pendiente (tras un reseteo por mail): un token solo nunca reemplaza una llave
    // ni borra datos de una cuenta que la tiene. El WHERE evita que dos pedidos a la vez la pongan los dos.
    $db = db();
    $db->beginTransaction();
    $st = $db->prepare('UPDATE users SET wrapped_key = ?, rev = rev + 1, updated_at = ? WHERE id = ? AND wrapped_key IS NULL');
    $st->execute([$wrapped, now(), $u['id']]);
    if ($st->rowCount() === 0) {
        $db->rollBack();
        fail(409, 'La cuenta ya tiene una llave.', 'has_key');
    }
    if ($wipe) $db->prepare('DELETE FROM items WHERE user_id = ?')->execute([$u['id']]);
    $db->commit();
    respond(['ok' => true]);
}

function act_change_password(): never
{
    $u = require_user();
    $old = key_param('auth_old');
    $auth = key_param('auth');
    $salt = salt_param();
    $iter = iterations_param();
    $wrapped = str_param('wrapped_key', 1000);
    throttle('pwcheck', (string)$u['id'], 10, 900); // por cuenta: los intentos de login de otros no lo bloquean
    if (!password_verify($old, $u['auth_hash'])) fail(401, 'La contraseña actual no es correcta.', 'bad_credentials');
    clear_login_attempts($u['email']);
    clear_attempts('pwcheck', (string)$u['id']);
    db()->prepare('UPDATE users SET auth_hash = ?, kdf_salt = ?, kdf_iter = ?, wrapped_key = ?, updated_at = ? WHERE id = ?')
        ->execute([password_hash($auth, PASSWORD_DEFAULT), $salt, $iter, $wrapped, now(), $u['id']]);
    revoke_tokens((int)$u['id'], $u['token_hash']); // las otras PCs vuelven a pedir la contraseña
    db()->prepare('DELETE FROM resets WHERE user_id = ?')->execute([$u['id']]); // links de recuperación pendientes
    respond(['ok' => true]);
}

function act_delete_account(): never
{
    $u = require_user();
    $auth = key_param('auth');
    throttle('pwcheck', (string)$u['id'], 10, 900);
    if (!password_verify($auth, $u['auth_hash'])) fail(401, 'La contraseña no es correcta.', 'bad_credentials');
    db()->prepare('DELETE FROM users WHERE id = ?')->execute([$u['id']]); // ítems y tokens se borran en cascada
    respond(['ok' => true]);
}

// ============================================================ recuperación

function act_forgot(): never
{
    $email = email_param();
    throttle('forgot-ip', client_ip(), 10, 3600);
    throttle('forgot', $email, 3, 3600);
    $u = find_user($email);
    if (!$u) respond(['ok' => true]);

    $token = bin2hex(random_bytes(32));
    db()->prepare('INSERT INTO resets (token_hash, user_id, expires_at, used) VALUES (?, ?, ?, 0)')
        ->execute([hash('sha256', $token), $u['id'], gmdate('Y-m-d H:i:s', time() + 3600)]);
    // Siempre la misma respuesta, exista o no la cuenta, y antes de mandar el mail (que tarda):
    // ni la respuesta ni el tiempo revelan qué mails tienen cuenta. Si el mail falla, queda en el log.
    respond_then(['ok' => true]);
    require_once __DIR__ . '/lib/mail.php';
    $link = rtrim(config()['base_url'], '/') . '/reset.php#' . $token;
    $safe = htmlspecialchars($link, ENT_QUOTES);
    try {
        send_mail($email, 'Melon: cambiar la contraseña',
            "<p>Pediste cambiar la contraseña de tu cuenta de Melon.</p>"
            . "<p><a href=\"$safe\">Elegir una contraseña nueva</a> (el link vence en 1 hora).</p>"
            . "<p>Después abrí Melon en una PC donde ya tengas la cuenta iniciada: te va a pedir la contraseña nueva "
            . "y tus sesiones siguen como estaban.</p><p>Si no lo pediste vos, ignorá este mail.</p>",
            "Pediste cambiar la contraseña de tu cuenta de Melon.\n\nElegí una nueva en: $link\n(vence en 1 hora)\n\n"
            . "Después abrí Melon en una PC donde ya tengas la cuenta iniciada: te va a pedir la contraseña nueva.\n\n"
            . "Si no lo pediste vos, ignorá este mail.");
    } catch (Throwable $e) {
        error_log('melon forgot mail: ' . $e->getMessage());
    }
    exit;
}

/** Desde reset.php: contraseña nueva (derivada en el navegador). La llave de los datos queda pendiente. */
function act_reset(): never
{
    $token = str_param('token', 64);
    $auth = key_param('auth');
    $salt = salt_param();
    $iter = iterations_param();
    throttle('reset-ip', client_ip(), 20, 3600);
    if (!preg_match('/^[0-9a-f]{64}$/', $token)) fail(400, 'Link inválido.', 'bad_token');

    $db = db();
    $st = $db->prepare('SELECT * FROM resets WHERE token_hash = ?');
    $st->execute([hash('sha256', $token)]);
    $r = $st->fetch();
    if (!$r || $r['used'] || strtotime($r['expires_at'] . ' UTC') < time())
        fail(400, 'El link venció o ya se usó. Pedí otro desde Melon.', 'bad_token');

    $db->beginTransaction();
    // este link y cualquier otro pendiente de la cuenta dejan de servir
    $db->prepare('DELETE FROM resets WHERE user_id = ?')->execute([$r['user_id']]);
    $db->prepare('UPDATE users SET auth_hash = ?, kdf_salt = ?, kdf_iter = ?, wrapped_key = NULL, updated_at = ? WHERE id = ?')
       ->execute([password_hash($auth, PASSWORD_DEFAULT), $salt, $iter, now(), $r['user_id']]);
    revoke_tokens((int)$r['user_id']);
    $db->commit();
    // quien recuperó la cuenta por mail puede entrar enseguida, aunque alguien haya bloqueado el login
    $e = $db->prepare('SELECT email FROM users WHERE id = ?');
    $e->execute([$r['user_id']]);
    if (($email = $e->fetchColumn()) !== false) clear_login_attempts((string)$email);
    respond(['ok' => true]);
}

// ============================================================ sincronización

/**
 * Sube los cambios de la PC y devuelve lo que cambió en el servidor desde "since".
 * Cada ítem es un blob cifrado con su id; gana la última escritura que llega.
 * Entrada: { since: int, changes: [ { id, data|null, deleted: bool } ] }
 * Salida:  { rev: int, items: [ { id, data, deleted, rev } ] }  (estado actual de cada ítem cambiado)
 */
function act_sync(): never
{
    $u = require_user();
    if ($u['wrapped_key'] === null) fail(409, 'Hay que volver a cifrar la llave de los datos.', 'key_reset');
    $since = input()['since'] ?? 0;
    $changes = input()['changes'] ?? [];
    if (!is_int($since) || $since < 0 || !is_array($changes) || count($changes) > MAX_CHANGES)
        fail(400, 'Pedido de sincronización inválido.', 'bad_request');

    $db = db();
    $uid = (int)$u['id'];
    if ($changes) {
        $db->beginTransaction();
        // Bloquear al usuario para numerar los cambios en orden.
        if (is_sqlite()) $db->exec('UPDATE users SET rev = rev WHERE id = ' . $uid);
        $st = $db->prepare('SELECT rev FROM users WHERE id = ?' . (is_sqlite() ? '' : ' FOR UPDATE'));
        $st->execute([$uid]);
        $rev = (int)$st->fetchColumn();

        $upd = $db->prepare('UPDATE items SET data = ?, deleted = ?, rev = ?, updated_at = ? WHERE user_id = ? AND item_id = ?');
        $ins = $db->prepare('INSERT INTO items (user_id, item_id, data, deleted, rev, updated_at) VALUES (?, ?, ?, ?, ?, ?)');
        foreach ($changes as $c) {
            $id = $c['id'] ?? null;
            $deleted = ($c['deleted'] ?? false) === true;
            $data = $deleted ? null : ($c['data'] ?? null);
            if (!is_string($id) || !preg_match('/^[A-Za-z0-9_.:\-]{1,64}$/', $id)
                || (!$deleted && (!is_string($data) || $data === '' || strlen($data) > MAX_ITEM_BYTES))) {
                $db->rollBack();
                fail(400, 'Ítem inválido en la sincronización.', 'bad_item');
            }
            $upd->execute([$data, $deleted ? 1 : 0, $rev + 1, now(), $uid, $id]);
            if ($upd->rowCount() === 0) {
                // Borrar algo que el servidor nunca tuvo: no hace falta guardar la marca de borrado.
                if ($deleted) continue;
                $ins->execute([$uid, $id, $data, 0, $rev + 1, now()]);
            }
            $rev++;
        }
        // Las marcas de borrado viejas se purgan (las PCs ya se enteraron) y todo lo demás cuenta para el cupo.
        $days = (int)(config()['tombstone_days'] ?? 90);
        if ($days > 0)
            $db->prepare('DELETE FROM items WHERE user_id = ? AND deleted = 1 AND updated_at < ?')
               ->execute([$uid, gmdate('Y-m-d H:i:s', time() - $days * 86400)]);
        $max = (int)(config()['max_items'] ?? 20000);
        $maxBytes = (int)(config()['max_bytes'] ?? 50 * 1024 * 1024);
        if ($max > 0 || $maxBytes > 0) {
            $n = $db->prepare('SELECT COUNT(*), COALESCE(SUM(LENGTH(data)), 0) FROM items WHERE user_id = ?');
            $n->execute([$uid]);
            [$count, $bytes] = array_map('intval', $n->fetch(PDO::FETCH_NUM));
            if (($max > 0 && $count > $max) || ($maxBytes > 0 && $bytes > $maxBytes)) {
                $db->rollBack();
                fail(413, $max > 0 && $count > $max
                    ? "La cuenta llegó al máximo de $max elementos que permite este servidor."
                    : 'La cuenta llegó al espacio máximo que permite este servidor (' . round($maxBytes / 1048576, 1) . ' MB).', 'quota');
            }
        }
        $db->prepare('UPDATE users SET rev = ?, updated_at = ? WHERE id = ?')->execute([$rev, now(), $uid]);
        $db->commit();
    }

    $st = $db->prepare('SELECT item_id, data, deleted, rev FROM items WHERE user_id = ? AND rev > ? ORDER BY rev');
    $st->execute([$uid, $since]);
    $items = [];
    foreach ($st as $row)
        $items[] = ['id' => $row['item_id'], 'data' => $row['data'], 'deleted' => (bool)$row['deleted'], 'rev' => (int)$row['rev']];
    $cur = $db->prepare('SELECT rev FROM users WHERE id = ?');
    $cur->execute([$uid]);
    respond(['ok' => true, 'rev' => (int)$cur->fetchColumn(), 'items' => $items]);
}
