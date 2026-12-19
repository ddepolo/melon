// Publica una versión de Melon para el actualizador.
//
//   dotnet run --project tools/Melon.Publish -- 1.2.0 "Qué cambió en esta versión" [--public | --defaults <archivo>]
//
// 1. Compila Melon en Release, autocontenido (no hace falta instalar .NET en las PCs).
// 2. Le agrega defaults.json (servidor de sync y de actualizaciones de quien distribuye; ver BuildDefaults):
//    el de --defaults, o si no %USERPROFILE%\.melon\defaults.json si existe. Con --public, ninguno.
// 3. Arma publish/updates/Melon-1.2.0-win-x64.zip (con --public, en publish/public/) y una copia
//    Melon-win-x64.zip para el link de descarga fijo.
// 4. Firma la versión con la clave privada de %USERPROFILE%\.melon\update-signing-key.pem y escribe latest.json.
// Después se sube esa carpeta a la de actualizaciones (la de defaults.json, o los archivos de un Release público).
//
//   dotnet run --project tools/Melon.Publish -- --init-key   crea la clave (una sola vez) y muestra la pública
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Melon.Update;

var repo = FindRepo();
var keyFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".melon", "update-signing-key.pem");
var keySource = Path.Combine(repo, "src", "Melon", "Update", "UpdateKey.cs");

if (args.Length == 1 && args[0] == "--init-key")
{
    if (File.Exists(keyFile)) { Console.WriteLine($"Ya existe {keyFile}; no se pisa."); return 1; }
    Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
    var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    File.WriteAllText(keySource, $$"""
        namespace Melon.Update;

        /// <summary>
        /// Clave pública para verificar las actualizaciones. La privada está sólo en la PC de quien publica
        /// (%USERPROFILE%\.melon\update-signing-key.pem): si se pierde, las PCs instaladas ya no aceptan
        /// versiones nuevas y hay que reinstalar a mano. Generada por tools/Melon.Publish --init-key.
        /// </summary>
        internal static class UpdateKey
        {
            public const string PublicKey = "{{pub}}";
        }

        """);
    Console.WriteLine($"Clave privada: {keyFile}  ← HACÉ UNA COPIA DE RESPALDO (gestor de contraseñas, pendrive).");
    Console.WriteLine($"Clave pública escrita en {keySource}");
    return 0;
}

// Opciones: --public (sin defaults.json) o --defaults <archivo>; el resto son versión y notas.
var isPublic = false;
string? defaultsArg = null;
var rest = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--public") isPublic = true;
    else if (args[i] == "--defaults" && i + 1 < args.Length) defaultsArg = args[++i];
    else rest.Add(args[i]);
}
if (rest.Count < 1 || !Regex.IsMatch(rest[0], @"^\d+\.\d+\.\d+$") || (isPublic && defaultsArg != null))
{
    Console.WriteLine("Uso: dotnet run --project tools/Melon.Publish -- <versión x.y.z> [\"notas\"] [--public | --defaults <archivo>]   |   --init-key");
    return 2;
}
var version = rest[0];
var notes = rest.Count > 1 ? rest[1] : "";

// defaults.json de quien distribuye (nunca en el repo ni en las versiones públicas)
var defaultsFile = isPublic ? null
    : defaultsArg ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".melon", "defaults.json");
if (defaultsArg != null && !File.Exists(defaultsArg)) { Console.WriteLine($"No existe {defaultsArg}."); return 1; }
if (defaultsFile != null && !File.Exists(defaultsFile)) defaultsFile = null;
if (defaultsFile != null)
{
    try { using var _ = JsonDocument.Parse(File.ReadAllText(defaultsFile)); }
    catch (JsonException ex) { Console.WriteLine($"{defaultsFile} no es un JSON válido: {ex.Message}"); return 1; }
}

// Clave: tiene que corresponder a la pública que trae Melon.
if (!File.Exists(keyFile)) { Console.WriteLine($"No existe la clave {keyFile}. Creala con --init-key."); return 1; }
using var signer = ECDsa.Create();
signer.ImportFromPem(File.ReadAllText(keyFile));
var embedded = Regex.Match(File.ReadAllText(keySource), "PublicKey = \"([^\"]+)\"").Groups[1].Value;
if (Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()) != embedded)
{
    Console.WriteLine("La clave privada no corresponde a la pública de src/Melon/Update/UpdateKey.cs. No se publica.");
    return 1;
}

// 1. Compilar
var build = Path.Combine(repo, "publish", "build", version);
if (Directory.Exists(build)) Directory.Delete(build, true);
Run("dotnet", $"publish \"{Path.Combine(repo, "src", "Melon")}\" -c Release -r win-x64 --self-contained true " +
              $"-p:Version={version} -p:DebugType=none -p:SatelliteResourceLanguages=es -o \"{build}\"");
if (!File.Exists(Path.Combine(build, "Melon.exe"))) { Console.WriteLine("No se generó Melon.exe."); return 1; }

// 2. Valores por defecto de quien distribuye
var defaultsOut = Path.Combine(build, "defaults.json");
if (File.Exists(defaultsOut)) File.Delete(defaultsOut); // nunca viene del proyecto, pero por las dudas
if (defaultsFile != null) File.Copy(defaultsFile, defaultsOut);

// 3. Zip
var outDir = Path.Combine(repo, "publish", isPublic ? "public" : "updates");
Directory.CreateDirectory(outDir);
var file = $"Melon-{version}-win-x64.zip";
var zip = Path.Combine(outDir, file);
if (File.Exists(zip)) File.Delete(zip);
ZipFile.CreateFromDirectory(build, zip, CompressionLevel.Optimal, includeBaseDirectory: false);
File.Copy(zip, Path.Combine(outDir, "Melon-win-x64.zip"), overwrite: true);

// 4. Firmar y escribir latest.json
string sha;
using (var fs = File.OpenRead(zip)) sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
var size = new FileInfo(zip).Length;
var signature = signer.SignData(UpdateSignature.Payload(version, file, sha, size), HashAlgorithmName.SHA256);
var manifest = new
{
    version, file, sha256 = sha, size, notes,
    published = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
    signature = Convert.ToBase64String(signature),
};
File.WriteAllText(Path.Combine(outDir, "latest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

Console.WriteLine();
Console.WriteLine($"Listo: Melon {version}  ({size / 1024 / 1024.0:0.0} MB)");
Console.WriteLine(defaultsFile != null
    ? $"Con los valores por defecto de {defaultsFile}:\n  {File.ReadAllText(defaultsFile).Trim().Replace("\n", "\n  ")}"
    : "Sin defaults.json: versión pública (sin servidor de sync; se actualiza desde los Releases públicos).");
Console.WriteLine(isPublic
    ? $"Subí como archivos del Release estos archivos de {outDir}:"
    : $"Subí a la carpeta de actualizaciones estos archivos de {outDir}:");
Console.WriteLine($"  {file}\n  Melon-win-x64.zip   (link fijo para instalar en PCs nuevas)\n  latest.json         (subilo último: es el que anuncia la versión)");
return 0;

static void Run(string exe, string arguments)
{
    Console.WriteLine($"> {exe} {arguments}");
    using var p = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false })!;
    p.WaitForExit();
    if (p.ExitCode != 0) throw new Exception($"{exe} terminó con código {p.ExitCode}.");
}

static string FindRepo()
{
    for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "Melon.slnx"))) return d.FullName;
    throw new Exception("No encontré la carpeta del repo (Melon.slnx).");
}
