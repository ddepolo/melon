<?php
// Prueba de punta a punta de la API contra un servidor local:
//   MELON_CONFIG=server/tests/config.test.php php -d extension=pdo_sqlite -S 127.0.0.1:8765 -t server/public
//   php -d extension=pdo_sqlite server/tests/api_test.php
declare(strict_types=1);

$base = getenv('MELON_TEST_URL') ?: 'http://127.0.0.1:8765';
$mailLog = getenv('MELON_TEST_MAIL') ?: sys_get_temp_dir() . '/melon-test-mail.txt';
$fails = 0;

function call(string $action, array $body = [], ?string $token = null): array
{
    global $base;
    $headers = "Content-Type: application/json\r\n";
    if ($token) $headers .= "X-Melon-Token: $token\r\n";
    $ctx = stream_context_create(['http' => [
        'method' => 'POST', 'header' => $headers, 'content' => json_encode($body), 'ignore_errors' => true,
    ]]);
    $raw = file_get_contents("$base/api.php?a=$action", false, $ctx);
    preg_match('/\s(\d{3})\s/', $http_response_header[0], $m);
    $j = json_decode($raw, true) ?? ['raw' => $raw];
    $j['_status'] = (int)$m[1];
    return $j;
}

function check(string $what, bool $ok, $detail = null): void
{
    global $fails;
    echo ($ok ? "  ok   " : "  FALLA ") . $what . ($ok || $detail === null ? '' : '  → ' . json_encode($detail, JSON_UNESCAPED_UNICODE)) . "\n";
    if (!$ok) $fails++;
}

/** La base de la API de prueba (para simular el paso del tiempo). */
function testdb(): PDO
{
    return new PDO('sqlite:' . (getenv('MELON_TEST_DB') ?: sys_get_temp_dir() . '/melon-test.sqlite'));
}

$k = fn() => base64_encode(random_bytes(32));
$email = 'prueba' . bin2hex(random_bytes(3)) . '@ejemplo.com';
$auth = $k(); $salt = base64_encode(random_bytes(16));

echo "Cuenta\n";
$p1 = call('prelogin', ['email' => $email]); $p2 = call('prelogin', ['email' => $email]);
check('prelogin de mail sin cuenta: sal falsa estable', $p1['ok'] && $p1['salt'] === $p2['salt'] && $p1['iterations'] === 600000, $p1);
/** Último mail mandado a $to (del archivo de mails de prueba). */
function last_mail(string $to): string
{
    global $mailLog;
    $all = @file_get_contents($mailLog) ?: '';
    $parts = array_filter(explode("----\n", $all), fn($p) => str_starts_with($p, "To: $to\n"));
    return $parts ? end($parts) : '';
}
function code_for(string $to): ?string
{
    return preg_match('/Subject: Melon: tu código es (\d{6})/', last_mail($to), $m) ? $m[1] : null;
}
$reg = fn(array $extra = []) => call('register', $extra + ['email' => $email, 'auth' => $auth, 'salt' => $salt, 'iterations' => 600000, 'wrapped_key' => 'v1.LLAVE', 'device' => 'PC1']);

$r = $reg();
check('registro sin código (Melon viejo) → 400 need_code', $r['_status'] === 400 && $r['error'] === 'need_code', $r);
$c = call('register_code', ['email' => $email]);
$code = code_for($email);
check('pedir código: llega un mail con 6 dígitos', $c['ok'] && $code !== null, $c);
$wrong = $code === '000000' ? '111111' : '000000';
$r = $reg(['code' => $wrong]);
check('código incorrecto → 400 bad_code, con intentos restantes', $r['_status'] === 400 && $r['error'] === 'bad_code' && str_contains($r['message'], 'quedan 4'), $r);
$r = $reg(['code' => $code]);
check('registro con el código correcto', $r['ok'] && strlen($r['token']) === 64, $r);
$t1 = $r['token'];
$r = $reg(['code' => $code]);
check('el código no se puede volver a usar', $r['_status'] === 400 && $r['error'] === 'code_expired', $r);
$c = call('register_code', ['email' => $email]);
check('pedir código para un mail con cuenta: misma respuesta, pero el mail avisa y no trae código',
    $c['ok'] && str_contains(last_mail($email), 'ya tenés una cuenta') && code_for($email) === null, $c);
$r = $reg(['code' => '123456']);
check('registro de un mail con cuenta sin código válido: no revela que existe', $r['_status'] === 400 && $r['error'] === 'code_expired', $r);

$x = call('register_code', ['email' => 'alguien@otro-dominio.com']);
check('allowed_emails: un mail de otro dominio no puede pedir código → 403', $x['_status'] === 403 && $x['error'] === 'not_allowed', $x);
$x = call('register', ['email' => 'alguien@otro-dominio.com', 'auth' => $auth, 'salt' => $salt, 'iterations' => 600000, 'wrapped_key' => 'x', 'code' => '123456']);
check('allowed_emails: ni registrarse', $x['_status'] === 403 && $x['error'] === 'not_allowed', $x);

// cinco intentos fallidos invalidan el código
$email2 = 'otra' . bin2hex(random_bytes(3)) . '@ejemplo.com';
call('register_code', ['email' => $email2]);
$code2 = code_for($email2);
$bad = $code2 === '999999' ? '888888' : '999999';
for ($i = 0; $i < 5; $i++) call('register', ['email' => $email2, 'auth' => $auth, 'salt' => $salt, 'iterations' => 600000, 'wrapped_key' => 'x', 'code' => $bad]);
$r = call('register', ['email' => $email2, 'auth' => $auth, 'salt' => $salt, 'iterations' => 600000, 'wrapped_key' => 'x', 'code' => $code2]);
check('después de 5 intentos fallidos, ni el código correcto sirve', $r['_status'] === 400 && $r['error'] === 'code_expired', $r);
$p = call('prelogin', ['email' => strtoupper($email)]);
check('prelogin devuelve la sal real (mail sin distinguir mayúsculas)', $p['salt'] === $salt, $p);
check('login con clave incorrecta → 401', call('login', ['email' => $email, 'auth' => $k()])['_status'] === 401);
$l = call('login', ['email' => $email, 'auth' => $auth, 'device' => 'PC2']);
check('login correcto devuelve la llave cifrada', $l['ok'] && $l['wrapped_key'] === 'v1.LLAVE', $l);
$t2 = $l['token'];
check('sin token → 401', call('me')['_status'] === 401);
$me = call('me', [], $t1);
check('me: 2 dispositivos', $me['ok'] && count($me['devices']) === 2, $me);

echo "Sincronización\n";
$s = call('sync', ['since' => 0, 'changes' => [
    ['id' => 'n:a1', 'data' => 'v1.CIFRADO-A'], ['id' => 'n:b2', 'data' => 'v1.CIFRADO-B'], ['id' => 'kh:host', 'data' => 'v1.KH'],
]], $t1);
check('PC1 sube 3 ítems', $s['ok'] && $s['rev'] === 3 && count($s['items']) === 3, $s);
$s2 = call('sync', ['since' => 0, 'changes' => []], $t2);
check('PC2 los recibe', $s2['rev'] === 3 && count($s2['items']) === 3, $s2);
$s3 = call('sync', ['since' => 3, 'changes' => [['id' => 'n:a1', 'data' => 'v1.A2'], ['id' => 'n:b2', 'deleted' => true]]], $t2);
check('PC2 modifica uno y borra otro', $s3['rev'] === 5 && count($s3['items']) === 2, $s3);
$s4 = call('sync', ['since' => 3, 'changes' => []], $t1);
$byId = array_column($s4['items'], null, 'id');
check('PC1 ve el cambio y el borrado', ($byId['n:a1']['data'] ?? '') === 'v1.A2' && ($byId['n:b2']['deleted'] ?? false) === true && $byId['n:b2']['data'] === null, $s4);
check('sin cambios nuevos: lista vacía', call('sync', ['since' => 5], $t1)['items'] === []);
check('ítem con id inválido → 400', call('sync', ['since' => 0, 'changes' => [['id' => '../x', 'data' => 'a']]], $t1)['_status'] === 400);
$q = call('sync', ['since' => 5, 'changes' => [['id' => 'n:c3', 'data' => 'v1.C'], ['id' => 'n:d4', 'data' => 'v1.D'], ['id' => 'n:e5', 'data' => 'v1.E'], ['id' => 'n:f6', 'data' => 'v1.F']]], $t1);
check('max_items: pasar el máximo → 413 quota', $q['_status'] === 413 && $q['error'] === 'quota', $q);
check('max_items: no se guardó nada de ese pedido', call('sync', ['since' => 5], $t1)['items'] === []);
check('ítem demasiado grande → 400', call('sync', ['since' => 0, 'changes' => [['id' => 'big', 'data' => str_repeat('a', 70000)]]], $t1)['_status'] === 400);
$nd = call('sync', ['since' => 5, 'changes' => [['id' => 'n:nunca-existio', 'deleted' => true]]], $t1);
check('borrar algo que el servidor no tenía no guarda nada', ($nd['rev'] ?? -1) === 5 && $nd['items'] === [], $nd);
$qb = call('sync', ['since' => 5, 'changes' => [['id' => 'n:grande', 'data' => str_repeat('a', 120)]]], $t1);
check('max_bytes: pasar el espacio máximo → 413 quota', $qb['_status'] === 413 && $qb['error'] === 'quota', $qb);
check('max_bytes: no se guardó', call('sync', ['since' => 5], $t1)['items'] === []);

echo "Cambio de contraseña\n";
$auth2 = $k();
$c = call('change_password', ['auth_old' => $auth, 'auth' => $auth2, 'salt' => base64_encode(random_bytes(16)), 'iterations' => 600000, 'wrapped_key' => 'v1.LLAVE2'], $t1);
check('cambio de contraseña', $c['ok'] ?? false, $c);
check('la otra PC queda deslogueada', call('me', [], $t2)['_status'] === 401);
check('esta PC sigue', call('me', [], $t1)['ok'] ?? false);
check('login con la contraseña vieja falla', call('login', ['email' => $email, 'auth' => $auth])['_status'] === 401);

echo "Recuperación por mail\n";
@unlink($mailLog);
call('forgot', ['email' => $email]);
preg_match('/reset\.php#([0-9a-f]{64})/', @file_get_contents($mailLog) ?: '', $m);
$oldLink = $m[1] ?? '';
@unlink($mailLog);
$f = call('forgot', ['email' => $email]);
check('forgot responde ok', $f['ok'] ?? false, $f);
check('forgot de mail inexistente responde igual', (call('forgot', ['email' => 'nadie@ejemplo.com'])['ok'] ?? false));
$mail = @file_get_contents($mailLog) ?: '';
preg_match('/reset\.php#([0-9a-f]{64})/', $mail, $m);
check('llegó el mail con el link', isset($m[1]), $mail);
$resetToken = $m[1] ?? '';
$auth3 = $k(); $salt3 = base64_encode(random_bytes(16));
$rs = call('reset', ['token' => $resetToken, 'auth' => $auth3, 'salt' => $salt3, 'iterations' => 600000]);
check('reset con el link', $rs['ok'] ?? false, $rs);
check('usar un link invalida los otros pendientes', $oldLink !== '' && call('reset', ['token' => $oldLink, 'auth' => $auth3, 'salt' => $salt3, 'iterations' => 600000])['_status'] === 400);
check('el link no se puede reusar', call('reset', ['token' => $resetToken, 'auth' => $auth3, 'salt' => $salt3, 'iterations' => 600000])['_status'] === 400);
check('todas las sesiones se cerraron', call('me', [], $t1)['_status'] === 401);
$l3 = call('login', ['email' => $email, 'auth' => $auth3, 'device' => 'PC1']);
check('login con la contraseña nueva: llave pendiente (null)', ($l3['ok'] ?? false) && $l3['wrapped_key'] === null, $l3);
$t3 = $l3['token'];
check('sync bloqueado hasta re-cifrar la llave (409 key_reset)', ($x = call('sync', ['since' => 0], $t3))['_status'] === 409 && $x['error'] === 'key_reset', $x);
check('set_key', call('set_key', ['wrapped_key' => 'v1.LLAVE3'], $t3)['ok'] ?? false);
$s5 = call('sync', ['since' => 0], $t3);
check('los datos siguen ahí', ($s5['ok'] ?? false) && count(array_filter($s5['items'], fn($i) => !$i['deleted'])) === 2, $s5);
check('set_key otra vez → 409', call('set_key', ['wrapped_key' => 'x'], $t3)['_status'] === 409);
check('set_key con wipe y la llave puesta → 409', call('set_key', ['wrapped_key' => 'x', 'wipe' => true], $t3)['_status'] === 409);
$s6 = call('sync', ['since' => 0], $t3);
check('el wipe rechazado no borró nada', count(array_filter($s6['items'], fn($i) => !$i['deleted'])) === 2, $s6);
testdb()->exec("UPDATE items SET updated_at = '" . gmdate('Y-m-d H:i:s', time() - 100 * 86400) . "' WHERE item_id = 'n:b2'");
call('sync', ['since' => $s6['rev'], 'changes' => [['id' => 'n:a1', 'data' => 'v1.A3']]], $t3);
$ids = array_column(call('sync', ['since' => 0], $t3)['items'], 'id');
check('las marcas de borrado viejas se purgan', !in_array('n:b2', $ids, true) && in_array('n:a1', $ids, true), $ids);

echo "Límites y borrado\n";
$l4 = call('login', ['email' => $email, 'auth' => $auth3, 'device' => 'PC vieja']);
testdb()->prepare('UPDATE tokens SET last_used = ? WHERE token_hash = ?')->execute([gmdate('Y-m-d H:i:s', time() - 200 * 86400), hash('sha256', $l4['token'])]);
check('una sesión sin usar hace más de token_days vence', call('me', [], $l4['token'])['_status'] === 401);
check('las demás siguen', call('me', [], $t3)['ok'] ?? false);
$attack = function () use ($email, $k) {
    $codes = [];
    for ($i = 0; $i < 11; $i++) $codes[] = call('login', ['email' => $email, 'auth' => $k()])['_status'];
    return $codes;
};
$codes = $attack();
check('demasiados intentos de login → 429', end($codes) === 429, $codes);
check('desde esta IP, ni con la clave correcta', call('login', ['email' => $email, 'auth' => $auth3])['_status'] === 429);
// simular que el ataque vino de otra IP: el dueño, desde la suya, entra igual
testdb()->prepare("UPDATE attempts SET akey = ? WHERE kind = 'login'")->execute([hash('sha256', $email) . '|203.0.113.9']);
check('el ataque desde otra IP no bloquea al dueño', call('login', ['email' => $email, 'auth' => $auth3, 'device' => 'PC1'])['ok'] ?? false);
check('el login correcto borra los intentos', (int)testdb()->query("SELECT COUNT(*) FROM attempts WHERE kind IN ('login', 'login-mail')")->fetchColumn() === 0);
$attack();
check('los intentos de login no bloquean borrar la cuenta', call('delete_account', ['auth' => $k()], $t3)['_status'] === 401);
@unlink($mailLog);
call('forgot', ['email' => $email]);
preg_match('/reset\.php#([0-9a-f]{64})/', @file_get_contents($mailLog) ?: '', $m);
$auth4 = $k();
check('reset con el login bloqueado', call('reset', ['token' => $m[1] ?? '', 'auth' => $auth4, 'salt' => base64_encode(random_bytes(16)), 'iterations' => 600000])['ok'] ?? false);
$l5 = call('login', ['email' => $email, 'auth' => $auth4, 'device' => 'PC1']);
check('el reset destraba el login', $l5['ok'] ?? false, $l5);
$t4 = $l5['token'] ?? '';
$codes = [];
for ($i = 0; $i < 11; $i++) $codes[] = call('delete_account', ['auth' => $k()], $t4)['_status'];
check('borrar cuenta con clave incorrecta → 401, y a los 10 intentos → 429', $codes[0] === 401 && end($codes) === 429, $codes);
testdb()->exec("DELETE FROM attempts WHERE kind = 'pwcheck'"); // pasan los 15 minutos
check('borrar cuenta', call('delete_account', ['auth' => $auth4], $t4)['ok'] ?? false);
check('el token ya no sirve', call('me', [], $t4)['_status'] === 401);
check('GET → 405', @file_get_contents("$base/api.php?a=me", false, stream_context_create(['http' => ['ignore_errors' => true]])) !== false && str_contains($http_response_header[0], '405'));

testdb()->exec('DELETE FROM attempts'); // los límites por IP no traban la próxima corrida

echo $fails === 0 ? "\nTodo bien.\n" : "\n$fails prueba(s) fallaron.\n";
exit($fails === 0 ? 0 : 1);
