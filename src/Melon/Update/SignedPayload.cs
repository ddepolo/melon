using System.Text;

namespace Melon.Update;

/// <summary>Lo que se firma de cada versión. Lo comparten Melon (verifica) y tools/Melon.Publish (firma).</summary>
public static class UpdateSignature
{
    public static byte[] Payload(string version, string file, string sha256, long size) =>
        Encoding.UTF8.GetBytes($"melon-update-v1\n{version}\n{file}\n{sha256}\n{size}");
}
