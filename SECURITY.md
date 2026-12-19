# Seguridad

Melon guarda credenciales y abre conexiones a servidores, así que los problemas de seguridad se toman en serio.

## Reportar una vulnerabilidad

**No la publiques en un issue.** Reportala en privado desde la pestaña **Security** del repo → **Report a vulnerability** (GitHub la hace llegar sólo a quien mantiene el proyecto).

Contá:
- qué parte afecta (la app, el servidor de sincronización `server/` o el actualizador);
- cómo reproducirlo;
- qué podría hacer alguien que lo aproveche.

La idea es responder en pocos días, acordar el arreglo y publicarlo antes de dar los detalles a conocer, dándote el crédito si querés.

## Qué protege Melon

- **Contraseñas y passphrases guardadas:** cifradas con DPAPI; sólo tu usuario de Windows en esa PC puede leerlas.
- **Sincronización:** cifrada de punta a punta (PBKDF2-SHA256 y AES-256-GCM). El servidor no puede leer sesiones, contraseñas ni hosts. Detalles en [server/README.md](server/README.md).
- **Actualizaciones:** cada versión va firmada (ECDSA P-256). Melon rechaza cualquier paquete que no esté firmado con la clave de quien publica, aunque venga del servidor de descargas.

Si usás tu propio servidor de sincronización, revisá la sección de seguridad de [server/README.md](server/README.md#seguridad): HTTPS, `config.php` fuera de la carpeta pública y `allowed_emails`.
