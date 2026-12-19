namespace Melon.Update;

/// <summary>
/// Clave pública para verificar las actualizaciones. La privada está sólo en la PC de quien publica
/// (%USERPROFILE%\.melon\update-signing-key.pem): si se pierde, las PCs instaladas ya no aceptan
/// versiones nuevas y hay que reinstalar a mano. Generada por tools/Melon.Publish --init-key.
/// </summary>
internal static class UpdateKey
{
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAETipC9OEhg8XTBsTbM6Uk3w6a5TZmvA1aEjZrepLM9tzeQfPozKpKqpwC2T87fMGB6C9jUOrsSuDylEKJLmTMvg==";
}
