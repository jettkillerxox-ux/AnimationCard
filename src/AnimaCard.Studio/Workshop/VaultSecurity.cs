using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnimaCard.Shared;

namespace AnimaCard.Studio.Workshop;

/// <summary>
/// Carpeta protegida y cifrada para animaciones ocultas:
/// - Contraseña verificada mediante hash irreversible PBKDF2-SHA256 (150 000 iteraciones + salt de 128 bits).
/// - Archivos cifrados en disco con AES-256-GCM en %LOCALAPPDATA%\AnimaCard\vault\&lt;id&gt;\ (*.acvault),
///   incluyendo el nombre original del archivo dentro del bloque cifrado para que nadie pueda verlo ni abrirlo.
/// - Al desbloquear se descifran temporalmente en vault\.unlocked y se borran al bloquear o cerrar Studio.
/// </summary>
internal static class VaultSecurity
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int Iterations = 150_000;
    private static readonly byte[] FileMagic = { (byte)'A', (byte)'C', (byte)'V', (byte)'F' };

    private static string VaultConfigFile =>
        Path.Combine(Path.GetDirectoryName(AppPaths.LibraryFile)!, "vault.dat");

    public static string VaultRootDir
    {
        get
        {
            var local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AnimaCard", "vault");
            if (!Directory.Exists(local))
            {
                var di = Directory.CreateDirectory(local);
                try { di.Attributes |= FileAttributes.Hidden; } catch { }
            }
            return local;
        }
    }

    public static string UnlockedRootDir => Path.Combine(VaultRootDir, ".unlocked");

    public static string GetEncryptedDir(string id) => Path.Combine(VaultRootDir, id);

    public static string GetUnlockedDir(string id) => Path.Combine(UnlockedRootDir, id);

    private sealed record VaultRecord(int Version, int Iterations, string Salt, string? KeySalt, string Hash);

    public static bool HasPassword()
    {
        try
        {
            if (!File.Exists(VaultConfigFile)) return false;
            var rec = JsonSerializer.Deserialize<VaultRecord>(File.ReadAllText(VaultConfigFile), IpcJson.Options);
            return rec is not null && !string.IsNullOrEmpty(rec.Salt) && !string.IsNullOrEmpty(rec.Hash);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Guarda el hash irreversible de la contraseña y devuelve la clave AES-256 derivada para usar en RAM.</summary>
    public static byte[] SetPassword(string password)
    {
        byte[] authSalt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] keySalt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] pwdBytes = Encoding.UTF8.GetBytes(password);

        try
        {
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(pwdBytes, authSalt, Iterations, HashAlgorithmName.SHA256, HashBytes);
            byte[] key = Rfc2898DeriveBytes.Pbkdf2(pwdBytes, keySalt, Iterations, HashAlgorithmName.SHA256, KeyBytes);

            var rec = new VaultRecord(2, Iterations,
                Convert.ToBase64String(authSalt),
                Convert.ToBase64String(keySalt),
                Convert.ToBase64String(hash));

            Directory.CreateDirectory(Path.GetDirectoryName(VaultConfigFile)!);
            File.WriteAllText(VaultConfigFile, JsonSerializer.Serialize(rec, IpcJson.Options));
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwdBytes);
        }
    }

    /// <summary>Verifica la contraseña en tiempo constante y devuelve la clave AES-256 derivada si es correcta.</summary>
    public static byte[]? TryUnlock(string password)
    {
        try
        {
            if (!File.Exists(VaultConfigFile)) return null;
            var rec = JsonSerializer.Deserialize<VaultRecord>(File.ReadAllText(VaultConfigFile), IpcJson.Options);
            if (rec is null || string.IsNullOrEmpty(rec.Salt) || string.IsNullOrEmpty(rec.Hash))
                return null;

            byte[] authSalt = Convert.FromBase64String(rec.Salt);
            byte[] expected = Convert.FromBase64String(rec.Hash);
            int iters = rec.Iterations > 0 ? rec.Iterations : Iterations;
            byte[] pwdBytes = Encoding.UTF8.GetBytes(password);

            try
            {
                byte[] actual = Rfc2898DeriveBytes.Pbkdf2(pwdBytes, authSalt, iters, HashAlgorithmName.SHA256, expected.Length);
                if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                    return null;

                // Compatibilidad con vault.dat v1 sin KeySalt: usar un salt derivado determinista
                byte[] keySalt = !string.IsNullOrEmpty(rec.KeySalt)
                    ? Convert.FromBase64String(rec.KeySalt)
                    : SHA256.HashData(authSalt);

                return Rfc2898DeriveBytes.Pbkdf2(pwdBytes, keySalt, iters, HashAlgorithmName.SHA256, KeyBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pwdBytes);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Cifra todos los archivos de <paramref name="sourceFolder"/> con AES-256-GCM en la carpeta protegida
    /// y elimina la carpeta original de la Workshop y la miniatura en caché.
    /// </summary>
    public static string EncryptPackage(string id, string sourceFolder, byte[] key)
    {
        string encDir = GetEncryptedDir(id);
        string tmpDir = encDir + ".tmp";
        TryDeleteDir(tmpDir);
        Directory.CreateDirectory(tmpDir);

        int count = 0;
        if (Directory.Exists(sourceFolder))
        {
            using var aes = new AesGcm(key, TagBytes);
            foreach (var file in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories))
            {
                string relPath = Path.GetRelativePath(sourceFolder, file);
                byte[] relBytes = Encoding.UTF8.GetBytes(relPath);
                byte[] rawBytes = File.ReadAllBytes(file);

                byte[] plain = new byte[4 + relBytes.Length + rawBytes.Length];
                BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(0, 4), relBytes.Length);
                Buffer.BlockCopy(relBytes, 0, plain, 4, relBytes.Length);
                Buffer.BlockCopy(rawBytes, 0, plain, 4 + relBytes.Length, rawBytes.Length);

                byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
                byte[] cipher = new byte[plain.Length];
                byte[] tag = new byte[TagBytes];

                aes.Encrypt(nonce, plain, cipher, tag);
                CryptographicOperations.ZeroMemory(plain);

                string outPath = Path.Combine(tmpDir, $"{count:D4}.acvault");
                using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(FileMagic);
                    fs.Write(nonce);
                    fs.Write(tag);
                    fs.Write(cipher);
                }
                count++;
            }
        }

        if (count == 0)
        {
            TryDeleteDir(tmpDir);
            throw new InvalidOperationException("No se encontraron archivos para cifrar en la carpeta del paquete.");
        }

        TryDeleteDir(encDir);
        Directory.Move(tmpDir, encDir);

        // Eliminar carpeta original sin cifrar si está dentro de la Workshop
        if (!string.IsNullOrWhiteSpace(sourceFolder)
            && sourceFolder.StartsWith(AppPaths.WorkshopRootDir, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteDir(sourceFolder);
        }

        // Eliminar miniatura cacheada en claro para no delatar la animación oculta
        DeletePreviewCache(id);

        Log.Write(AppPaths.StudioLogFile, $"paquete {id} cifrado en carpeta protegida ({count} archivo(s))");
        return encDir;
    }

    /// <summary>Descifra los archivos de un paquete oculto hacia <paramref name="destFolder"/>.</summary>
    public static string? DecryptPackageTo(string id, string destFolder, byte[] key)
    {
        string encDir = GetEncryptedDir(id);
        if (!Directory.Exists(encDir)) return null;

        Directory.CreateDirectory(destFolder);
        try
        {
            var root = Directory.CreateDirectory(UnlockedRootDir);
            root.Attributes |= FileAttributes.Hidden;
        }
        catch { }

        string fullDest = Path.GetFullPath(destFolder);
        using var aes = new AesGcm(key, TagBytes);

        foreach (var file in Directory.EnumerateFiles(encDir, "*.acvault"))
        {
            byte[] data = File.ReadAllBytes(file);
            int headerLen = 4 + NonceBytes + TagBytes;
            if (data.Length < headerLen + 4) continue;
            if (data[0] != FileMagic[0] || data[1] != FileMagic[1] || data[2] != FileMagic[2] || data[3] != FileMagic[3])
                continue;

            var nonce = data.AsSpan(4, NonceBytes);
            var tag = data.AsSpan(4 + NonceBytes, TagBytes);
            var cipher = data.AsSpan(headerLen);
            byte[] plain = new byte[cipher.Length];

            aes.Decrypt(nonce, cipher, tag, plain);

            int relLen = BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(0, 4));
            if (relLen <= 0 || 4 + relLen > plain.Length) continue;

            string relPath = Encoding.UTF8.GetString(plain, 4, relLen);
            string targetPath = Path.GetFullPath(Path.Combine(fullDest, relPath));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase)) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
                fs.Write(plain, 4 + relLen, plain.Length - (4 + relLen));
        }

        return LocalLibrary.ListAssets(destFolder).FirstOrDefault();
    }

    /// <summary>Restaura un paquete oculto de vuelta a la carpeta normal de la Workshop y borra su copia cifrada.</summary>
    public static (string Folder, string? AssetPath) UnhidePackage(string id, string appId, byte[] key)
    {
        string targetFolder = AppPaths.WorkshopItemDir(appId, id);
        TryDeleteDir(targetFolder);

        string? asset = DecryptPackageTo(id, targetFolder, key);
        if (asset is null)
            throw new InvalidOperationException("No se pudo descifrar el paquete protegido.");

        DeleteEncryptedPackage(id);
        Log.Write(AppPaths.StudioLogFile, $"paquete {id} descifrado y restaurado a biblioteca normal");
        return (targetFolder, asset);
    }

    public static void DeleteEncryptedPackage(string id)
    {
        TryDeleteDir(GetEncryptedDir(id));
        TryDeleteDir(GetUnlockedDir(id));
    }

    /// <summary>Borra todos los archivos descifrados temporalmente al bloquear la bóveda o cerrar Studio.</summary>
    public static void WipeUnlockedSession()
    {
        TryDeleteDir(UnlockedRootDir);
    }

    private static void DeletePreviewCache(string id)
    {
        try
        {
            if (!Directory.Exists(AppPaths.PreviewCacheDir)) return;
            foreach (var f in Directory.EnumerateFiles(AppPaths.PreviewCacheDir, $"{id}.*"))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch { }
    }
}
