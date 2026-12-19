<?php
if (!defined('MELON')) { http_response_code(404); exit; }

require_once __DIR__ . '/PHPMailer/Exception.php';
require_once __DIR__ . '/PHPMailer/PHPMailer.php';
require_once __DIR__ . '/PHPMailer/SMTP.php';

use PHPMailer\PHPMailer\PHPMailer;

/** Envía un mail por SMTP. Lanza excepción si falla. */
function send_mail(string $to, string $subject, string $html, string $text): void
{
    // Pruebas locales: en vez de enviar, se escribe el mail en un archivo.
    if (!empty(config()['mail_log'])) {
        file_put_contents(config()['mail_log'], "To: $to\nSubject: $subject\n\n$text\n----\n", FILE_APPEND);
        return;
    }
    $s = config()['smtp'];
    $m = new PHPMailer(true);
    $m->isSMTP();
    $m->Host = $s['host'];
    $m->Port = (int)$s['port'];
    $m->SMTPAuth = ($s['user'] ?? '') !== '';
    $m->Username = $s['user'] ?? '';
    $m->Password = $s['pass'] ?? '';
    $secure = $s['secure'] ?? 'tls';
    if ($secure === 'ssl') $m->SMTPSecure = PHPMailer::ENCRYPTION_SMTPS;
    elseif ($secure === 'tls') $m->SMTPSecure = PHPMailer::ENCRYPTION_STARTTLS;
    else { $m->SMTPSecure = ''; $m->SMTPAutoTLS = false; }
    $m->CharSet = 'UTF-8';
    $m->setFrom($s['from'], $s['from_name'] ?? 'Melon');
    $m->addAddress($to);
    $m->Subject = $subject;
    $m->isHTML(true);
    $m->Body = $html;
    $m->AltBody = $text;
    $m->send();
}
