<?php
// Núcleo de la API de Melon: configuración, base de datos, respuestas JSON y sesiones (tokens).
// La API no puede leer los datos de los usuarios: llegan cifrados desde el cliente.
if (!defined('MELON')) { http_response_code(404); exit; }

const KDF_ITERATIONS = 600000;     // PBKDF2-SHA256 (el cliente lo usa con la sal de cada usuario)
const MAX_ITEM_BYTES = 65536;      // tamaño máximo de un ítem cifrado (base64)
const MAX_CHANGES = 5000;          // cambios por pedido de sincronización

function config(): array
{
    static $cfg;
    if ($cfg === null) {
        // Primero fuera de la carpeta pública (si PHP dejara de ejecutarse, no se podría bajar);
        // si no, junto a api.php. MELON_CONFIG: pruebas locales.
        $file = getenv('MELON_CONFIG') ?: (is_file(__DIR__ . '/../../config.php') ? __DIR__ . '/../../config.php' : __DIR__ . '/../config.php');
        if (!is_file($file)) fail(500, 'Falta config.php en el servidor (copiar config.sample.php).');
        $cfg = require $file;
        $secret = (string)($cfg['secret'] ?? '');
        if (strlen($secret) < 32 || str_starts_with($secret, 'CAMBIAR'))
            fail(500, "Falta configurar 'secret' en config.php (un texto al azar de 32 caracteres o más).", 'config');
    }
    return $cfg;
}

function db(): PDO
{
    static $pdo;
    if ($pdo === null) {
        $c = config();
        $opts = [PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION, PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_ASSOC];
        if (str_starts_with($c['db_dsn'], 'mysql:')) $opts[PDO::MYSQL_ATTR_FOUND_ROWS] = true;
        $pdo = new PDO($c['db_dsn'], $c['db_user'] ?? null, $c['db_pass'] ?? null, $opts);
        if (is_sqlite()) {
            $pdo->exec('PRAGMA foreign_keys = ON');
            $pdo->exec('PRAGMA busy_timeout = 5000');
            ensure_sqlite_schema($pdo);
        }
    }
    return $pdo;
}

function is_sqlite(): bool
{
    return str_starts_with(config()['db_dsn'], 'sqlite:');
}

/** Sólo para pruebas locales: crea las tablas en SQLite a partir de schema.sql. */
function ensure_sqlite_schema(PDO $pdo): void
{
    // email_codes es la última tabla agregada: si está, el esquema está al día (todo usa IF NOT EXISTS)
    if ($pdo->query("SELECT name FROM sqlite_master WHERE type='table' AND name='email_codes'")->fetch()) return;
    $sql = file_get_contents(__DIR__ . '/../../schema.sql');
    // Adaptar lo específico de MySQL.
    $sql = preg_replace('/\bINT UNSIGNED NOT NULL AUTO_INCREMENT\b/i', 'INTEGER', $sql);
    $sql = preg_replace('/\bBIGINT UNSIGNED\b/i', 'INTEGER', $sql);
    $sql = preg_replace('/\bINT UNSIGNED\b/i', 'INTEGER', $sql);
    $sql = preg_replace('/\) ENGINE=.*?;/s', ');', $sql);
    $sql = preg_replace('/UNIQUE KEY \w+ \(/', 'UNIQUE (', $sql);
    $sql = preg_replace('/,\s*KEY \w+ \(([^)]*)\)/', '', $sql);
    $pdo->exec($sql);
}

function now(): string
{
    return gmdate('Y-m-d H:i:s');
}

// ----------------------------------------------------------------- respuestas

function respond(array $data, int $status = 200): never
{
    http_response_code($status);
    header('Content-Type: application/json; charset=utf-8');
    header('Cache-Control: no-store');
    header('X-Content-Type-Options: nosniff');
    echo json_encode($data, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
    exit;
}

/** Responde y corta la conexión con el cliente, pero el script sigue (para trabajo lento posterior). */
function respond_then(array $data): void
{
    $body = json_encode($data, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
    http_response_code(200);
    header('Content-Type: application/json; charset=utf-8');
    header('Cache-Control: no-store');
    header('X-Content-Type-Options: nosniff');
    header('Content-Length: ' . strlen($body));
    header('Connection: close');
    ignore_user_abort(true);
    echo $body;
    if (function_exists('fastcgi_finish_request')) fastcgi_finish_request();
    else { while (ob_get_level() > 0) ob_end_flush(); flush(); }
}

/** Error para el cliente. $code es estable (lo usa el programa); $message es para mostrar. */
function fail(int $status, string $message, string $code = 'error'): never
{
    respond(['ok' => false, 'error' => $code, 'message' => $message], $status);
}

function input(): array
{
    static $in;
    if ($in === null) {
        $raw = file_get_contents('php://input');
        if (strlen($raw) > 16 * 1024 * 1024) fail(413, 'Pedido demasiado grande.', 'too_large');
        $in = $raw === '' ? [] : json_decode($raw, true);
        if (!is_array($in)) fail(400, 'JSON inválido.', 'bad_request');
    }
    return $in;
}

function str_param(string $name, int $max = 255, bool $required = true): ?string
{
    $v = input()[$name] ?? null;
    if ($v === null || $v === '') {
        if ($required) fail(400, "Falta el dato '$name'.", 'bad_request');
        return null;
    }
    if (!is_string($v) || strlen($v) > $max) fail(400, "Dato '$name' inválido.", 'bad_request');
    return $v;
}

function email_param(): string
{
    $e = strtolower(trim(str_param('email', 190)));
    if (!filter_var($e, FILTER_VALIDATE_EMAIL)) fail(400, 'El mail no es válido.', 'bad_email');
    return $e;
}

/** Clave derivada en el cliente (32 bytes en base64). */
function key_param(string $name): string
{
    $v = str_param($name, 100);
    $bin = base64_decode($v, true);
    if ($bin === false || strlen($bin) !== 32) fail(400, "Dato '$name' inválido.", 'bad_request');
    return $v;
}

function salt_param(): string
{
    $v = str_param('salt', 100);
    $bin = base64_decode($v, true);
    if ($bin === false || strlen($bin) < 16) fail(400, 'Sal inválida.', 'bad_request');
    return $v;
}

function iterations_param(): int
{
    $i = input()['iterations'] ?? null;
    if (!is_int($i) || $i < 100000 || $i > 10000000) fail(400, 'Iteraciones inválidas.', 'bad_request');
    return $i;
}

/**
 * ¿Se puede crear una cuenta con este mail? config 'allowed_emails': lista de mails exactos o
 * de dominios ("@empresa.com"). Vacía o ausente = cualquiera.
 */
function email_allowed(string $email): bool
{
    $list = config()['allowed_emails'] ?? [];
    if (!is_array($list) || !$list) return true;
    foreach ($list as $a) {
        $a = strtolower(trim((string)$a));
        if ($a === '') continue;
        if ($a[0] === '@' ? str_ends_with($email, $a) : $email === $a) return true;
    }
    return false;
}

function client_ip(): string
{
    return $_SERVER['REMOTE_ADDR'] ?? '';
}

// -------------------------------------------------------- límites de intentos

/** Cuenta un intento y corta si en la ventana hubo más de $max. */
function throttle(string $kind, string $key, int $max, int $windowSeconds): void
{
    $db = db();
    $since = gmdate('Y-m-d H:i:s', time() - $windowSeconds);
    $st = $db->prepare('SELECT COUNT(*) FROM attempts WHERE kind = ? AND akey = ? AND at > ?');
    $st->execute([$kind, $key, $since]);
    if ((int)$st->fetchColumn() >= $max)
        fail(429, 'Demasiados intentos. Esperá unos minutos y volvé a probar.', 'throttled');
    $db->prepare('INSERT INTO attempts (kind, akey, at) VALUES (?, ?, ?)')->execute([$kind, $key, now()]);
    // limpieza ocasional
    if (random_int(1, 50) === 1)
        $db->prepare('DELETE FROM attempts WHERE at < ?')->execute([gmdate('Y-m-d H:i:s', time() - 86400)]);
}

function clear_attempts(string $kind, string $key): void
{
    db()->prepare('DELETE FROM attempts WHERE kind = ? AND akey = ?')->execute([$kind, $key]);
}

/** Clave del límite de login por mail+IP (el mail va como hash para que entre en la columna). */
function login_key(string $email): string
{
    return hash('sha256', $email) . '|' . client_ip();
}

/** Borra los intentos de login de un mail, desde cualquier IP (login correcto, reseteo, cambio de contraseña). */
function clear_login_attempts(string $email): void
{
    db()->prepare("DELETE FROM attempts WHERE (kind = 'login-mail' AND akey = ?) OR (kind = 'login' AND akey LIKE ?)")
        ->execute([$email, hash('sha256', $email) . '|%']);
}

// --------------------------------------------------------------------- tokens

function new_token(int $userId, string $device): string
{
    $token = bin2hex(random_bytes(32));
    db()->prepare('INSERT INTO tokens (token_hash, user_id, device, created_at, last_used) VALUES (?, ?, ?, ?, ?)')
        ->execute([hash('sha256', $token), $userId, mb_substr($device, 0, 100), now(), now()]);
    return $token;
}

function bearer_token(): ?string
{
    // Algunos servidores (PHP-FPM detrás de nginx) no pasan Authorization: también se acepta X-Melon-Token.
    $h = $_SERVER['HTTP_AUTHORIZATION'] ?? $_SERVER['REDIRECT_HTTP_AUTHORIZATION'] ?? '';
    if (preg_match('/^Bearer\s+([0-9a-f]{64})$/i', $h, $m)) return strtolower($m[1]);
    $x = $_SERVER['HTTP_X_MELON_TOKEN'] ?? '';
    return preg_match('/^[0-9a-f]{64}$/i', $x) ? strtolower($x) : null;
}

/** Usuario de la sesión actual, o corta con 401. */
function require_user(): array
{
    $token = bearer_token();
    if ($token === null) fail(401, 'Sesión no iniciada.', 'unauthorized');
    $hash = hash('sha256', $token);
    $st = db()->prepare('SELECT u.*, t.token_hash, t.last_used FROM tokens t JOIN users u ON u.id = t.user_id WHERE t.token_hash = ?');
    $st->execute([$hash]);
    $u = $st->fetch();
    if (!$u) fail(401, 'La sesión venció o se cerró. Volvé a iniciar sesión.', 'unauthorized');
    // Una sesión que no se usa en token_days días (por defecto 180) vence.
    $days = (int)(config()['token_days'] ?? 180);
    if ($days > 0 && strtotime($u['last_used'] . ' UTC') < time() - $days * 86400) {
        db()->prepare('DELETE FROM tokens WHERE token_hash = ?')->execute([$hash]);
        fail(401, 'La sesión venció o se cerró. Volvé a iniciar sesión.', 'unauthorized');
    }
    if (strtotime($u['last_used'] . ' UTC') < time() - 300)
        db()->prepare('UPDATE tokens SET last_used = ? WHERE token_hash = ?')->execute([now(), $hash]);
    return $u;
}

function revoke_tokens(int $userId, ?string $exceptHash = null): void
{
    if ($exceptHash === null)
        db()->prepare('DELETE FROM tokens WHERE user_id = ?')->execute([$userId]);
    else
        db()->prepare('DELETE FROM tokens WHERE user_id = ? AND token_hash <> ?')->execute([$userId, $exceptHash]);
}

function find_user(string $email): ?array
{
    $st = db()->prepare('SELECT * FROM users WHERE email = ?');
    $st->execute([$email]);
    return $st->fetch() ?: null;
}
