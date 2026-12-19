# Cómo contribuir a Melon

¡Gracias por querer sumar! Melon es libre y gratuito, y la idea es que siga así: todo lo que se aporte queda para todos, bajo la misma [licencia MIT](LICENSE.txt).

*Contributions in English are welcome too.*

## Formas de ayudar

- **Probar y reportar errores:** abrí un issue con qué hiciste, qué esperabas y qué pasó. Sumá la versión de Melon (abajo a la derecha) y la de Windows. Si es de conexión, ayuda saber el tipo de servidor (OpenSSH, Windows, un switch…). **No pegues contraseñas, claves, IPs ni nombres de tus servidores**: reemplazalos por ejemplos.
- **Proponer ideas:** un issue contando para qué te serviría. Hay algunas en la [hoja de ruta](README.md#hoja-de-ruta).
- **Código, traducciones o documentación:** un pull request. Para cambios grandes, conviene abrir antes un issue y charlarlo, así nadie trabaja de más.

## Compilar y probar

Requisitos: Windows, el SDK de .NET 10 y el WebView2 Runtime.

```powershell
dotnet build Melon.slnx
dotnet run --project src/Melon
dotnet run --project tests/Melon.TunnelTests
```

Para probar sin tocar tus sesiones reales, usá otra carpeta de datos: `$env:MELON_DATA_DIR = "$env:TEMP\melon-prueba"` antes de `dotnet run`.

El servidor de sincronización (`server/`) es PHP puro; sus pruebas corren con SQLite, sin MySQL (ver [server/README.md](server/README.md#pruebas-en-la-pc-sin-mysql)).

## Qué tener en cuenta en un pull request

- **Un tema por pull request**, con una descripción de qué cambia y cómo lo probaste.
- **Seguir el estilo del código que ya existe.** La interfaz y los mensajes están en español rioplatense ("vos"), claros y cortos.
- **Seguridad primero:** las contraseñas se guardan con DPAPI, lo que se sincroniza va cifrado de punta a punta y el servidor nunca puede leerlo. Un cambio no puede debilitar eso.
- **Sin dependencias nuevas sin necesidad.** Si sumás una, tiene que tener una licencia compatible con MIT y agregarse a [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
- **Sin datos reales** en ejemplos ni pruebas: para direcciones usá `192.0.2.x` o `ejemplo.com`, y para usuarios `usuario`.
- Si cambia algo que se ve o se usa, actualizá el [README](README.md).

Al enviar un pull request aceptás que tu aporte se publique bajo la licencia MIT del proyecto.

## Trato

Se espera respeto y buena fe en issues, pull requests y comentarios. Las críticas van al código, no a las personas.
