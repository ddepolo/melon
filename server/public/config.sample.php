<?php
// Copiá este archivo como config.php y completalo. config.php NO va al repo.
// Mejor ponelo una carpeta más arriba que api.php, fuera de lo que publica la web (Melon lo busca
// primero ahí). Si queda junto a api.php, pedido por la web no muestra nada: sólo devuelve un array.
return [
    // Base de datos. MySQL/MariaDB en el servidor:
    'db_dsn'  => 'mysql:host=localhost;dbname=melon;charset=utf8mb4',
    'db_user' => 'melon',
    'db_pass' => 'CAMBIAR',
    // Para probar en la PC sin MySQL: 'db_dsn' => 'sqlite:' . __DIR__ . '/../melon-test.sqlite',

    // Texto largo al azar (por ejemplo: php -r "echo bin2hex(random_bytes(32));").
    // Se usa para que la API no revele qué mails tienen cuenta.
    'secret' => 'CAMBIAR-POR-64-CARACTERES-AL-AZAR',

    // Dirección pública de esta carpeta, sin / al final (para el link del mail de recuperación).
    'base_url' => 'https://ejemplo.com/melon',

    // Correo saliente para "olvidé mi contraseña" (PHPMailer por SMTP).
    'smtp' => [
        'host'      => 'smtp.ejemplo.com',
        'port'      => 587,
        'secure'    => 'tls',          // 'tls' (STARTTLS, puerto 587), 'ssl' (puerto 465) o '' (sin cifrar)
        'user'      => 'no-responder@ejemplo.com',
        'pass'      => 'CAMBIAR',
        'from'      => 'no-responder@ejemplo.com',
        'from_name' => 'Melon',
    ],

    // Quién puede crear cuentas: mails exactos o dominios ('@empresa.com'). Vacío = cualquiera.
    // Si el servidor es sólo para vos o tu equipo, completalo: si no, cualquiera puede usarlo.
    'allowed_emails' => [],

    // Máximo de sesiones, carpetas y demás elementos por cuenta (0 = sin límite).
    'max_items' => 20000,

    // Espacio máximo por cuenta, en bytes (0 = sin límite). Una cuenta normal usa pocos KB.
    'max_bytes' => 50 * 1024 * 1024,

    // Días que se guardan las marcas de "esto se borró" para avisarle a las otras PCs (0 = siempre).
    'tombstone_days' => 90,

    // Una PC que no sincroniza en esta cantidad de días tiene que volver a iniciar sesión (0 = nunca).
    'token_days' => 180,

    // Para una futura versión web en otro dominio (CORS). Vacío = no se permite.
    'cors_origin' => '',
];
