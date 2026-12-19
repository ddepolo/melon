-- Base de datos de Melon (MySQL 5.7+ / MariaDB 10.3+).
-- Crear la base y un usuario propio, y ejecutar este archivo (por ejemplo, desde phpMyAdmin de aaPanel).
-- El servidor sólo guarda datos cifrados: no puede leer sesiones ni contraseñas.

CREATE TABLE IF NOT EXISTS users (
    id           INT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
    email        VARCHAR(190) NOT NULL,
    auth_hash    VARCHAR(255) NOT NULL,            -- password_hash() de la clave de acceso derivada en el cliente
    kdf_salt     VARCHAR(64)  NOT NULL,            -- sal de PBKDF2 (base64), la elige el cliente
    kdf_iter     INT UNSIGNED NOT NULL,
    wrapped_key  TEXT NULL,                        -- llave de los datos, cifrada con la contraseña (NULL tras un reseteo por mail)
    rev          BIGINT UNSIGNED NOT NULL DEFAULT 0, -- contador de cambios de este usuario
    created_at   DATETIME NOT NULL,
    updated_at   DATETIME NOT NULL,
    UNIQUE KEY users_email (email)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS tokens (
    token_hash   CHAR(64) NOT NULL PRIMARY KEY,    -- sha256 del token (el token en sí no se guarda)
    user_id      INT UNSIGNED NOT NULL,
    device       VARCHAR(100) NOT NULL DEFAULT '',
    created_at   DATETIME NOT NULL,
    last_used    DATETIME NOT NULL,
    KEY tokens_user (user_id),
    CONSTRAINT tokens_user_fk FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS items (
    user_id      INT UNSIGNED NOT NULL,
    item_id      VARCHAR(64) NOT NULL,             -- id de la sesión/carpeta/host (no revela el contenido)
    data         MEDIUMTEXT NULL,                  -- contenido cifrado (AES-256-GCM, base64)
    deleted      TINYINT(1) NOT NULL DEFAULT 0,
    rev          BIGINT UNSIGNED NOT NULL,
    updated_at   DATETIME NOT NULL,
    PRIMARY KEY (user_id, item_id),
    KEY items_rev (user_id, rev),
    CONSTRAINT items_user_fk FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS resets (
    token_hash   CHAR(64) NOT NULL PRIMARY KEY,
    user_id      INT UNSIGNED NOT NULL,
    expires_at   DATETIME NOT NULL,
    used         TINYINT(1) NOT NULL DEFAULT 0,
    CONSTRAINT resets_user_fk FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS attempts (
    id           INT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
    kind         VARCHAR(20) NOT NULL,
    akey         VARCHAR(190) NOT NULL,
    at           DATETIME NOT NULL,
    KEY attempts_lookup (kind, akey, at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- Códigos para confirmar el mail al crear una cuenta (la cuenta recién se crea con el código correcto).
CREATE TABLE IF NOT EXISTS email_codes (
    email        VARCHAR(190) NOT NULL PRIMARY KEY,
    code_hash    CHAR(64) NOT NULL,                -- hmac del código (el código en sí no se guarda)
    expires_at   DATETIME NOT NULL,
    attempts     INT UNSIGNED NOT NULL DEFAULT 0,  -- intentos fallidos con este código
    created_at   DATETIME NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
