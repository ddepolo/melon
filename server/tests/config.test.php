<?php
// Configuración para probar la API en la PC (SQLite + mails a un archivo).
return [
    'db_dsn' => 'sqlite:' . (getenv('MELON_TEST_DB') ?: sys_get_temp_dir() . '/melon-test.sqlite'),
    'secret' => 'test-secret-de-prueba-0123456789abcdef',
    'allowed_emails' => ['@ejemplo.com'],
    'max_items' => 5,
    'max_bytes' => 100,
    'base_url' => 'http://127.0.0.1:8765',
    'mail_log' => getenv('MELON_TEST_MAIL') ?: sys_get_temp_dir() . '/melon-test-mail.txt',
    'smtp' => [],
    'cors_origin' => '',
];
