using System.Buffers.Binary;
using SF6Viewer.Formats.Hashing;

namespace SF6Viewer.Formats.Pak;

/// <summary>
/// Writes a "KPKA" v4.0 pak like the mod tools do (layout in <see cref="PakFile"/>): no table encryption, entries stored
/// uncompressed with checksum 0, data right after the table. Fluffy Mod Manager installs a mod folder holding a .pak
/// as the next patch pak, so it wins over the game's paks and over earlier pak mods.
/// </summary>
public static class PakWriter
{
    /// <param name="files">Game paths ("natives/stm/...") and their contents</param>
    public static void Write(string pakPath, IReadOnlyList<(string path, string sourceFile)> files)
    {
        const int entrySize = 48;
        var hashes = files.Select(f => Murmur3.PathHash(f.path)).ToList();
        if (hashes.Distinct().Count() != hashes.Count) throw new InvalidDataException("Two files in the pak have the same path");

        using var fs = new FileStream(pakPath, FileMode.Create, FileAccess.Write);
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, PakFile.Magic);
        header[4] = 4; header[5] = 0;                                     // version 4.0
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 0);    // no features
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)files.Count);
        fs.Write(header);

        var table = new byte[files.Count * entrySize];
        fs.Write(table);                                                  // filled in below
        for (int i = 0; i < files.Count; i++)
        {
            long offset = fs.Position;
            using (var src = File.OpenRead(files[i].sourceFile)) src.CopyTo(fs);
            long size = fs.Position - offset;
            var e = table.AsSpan(i * entrySize, entrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(e, (uint)hashes[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(e[4..], (uint)(hashes[i] >> 32));
            BinaryPrimitives.WriteInt64LittleEndian(e[8..], offset);
            BinaryPrimitives.WriteInt64LittleEndian(e[16..], size);
            BinaryPrimitives.WriteInt64LittleEndian(e[24..], size);
            // attributes 0 (stored), checksum 0
        }
        fs.Position = 16;
        fs.Write(table);
    }

    /// <summary>The same pak from path hashes and their contents (a mod's loose file, or an entry of a mod's own pak),
    /// written one after another. <paramref name="progress"/> gets the bytes written so far.</summary>
    public static void Write(string pakPath, IReadOnlyList<(ulong hash, Func<Stream> open)> files, Action<long>? progress = null, CancellationToken cancel = default)
    {
        const int entrySize = 48;
        if (files.Select(f => f.hash).Distinct().Count() != files.Count) throw new InvalidDataException("Two files in the pak have the same path");
        using var fs = new FileStream(pakPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, PakFile.Magic);
        header[4] = 4; header[5] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)files.Count);
        fs.Write(header);
        var table = new byte[files.Count * entrySize];
        fs.Write(table);
        long written = 0;
        for (int i = 0; i < files.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            long offset = fs.Position;
            using (var src = files[i].open()) src.CopyTo(fs, 1 << 20);
            long size = fs.Position - offset;
            written += size;
            progress?.Invoke(written);
            var e = table.AsSpan(i * entrySize, entrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(e, (uint)files[i].hash);
            BinaryPrimitives.WriteUInt32LittleEndian(e[4..], (uint)(files[i].hash >> 32));
            BinaryPrimitives.WriteInt64LittleEndian(e[8..], offset);
            BinaryPrimitives.WriteInt64LittleEndian(e[16..], size);
            BinaryPrimitives.WriteInt64LittleEndian(e[24..], size);
        }
        fs.Position = 16;
        fs.Write(table);
    }
}
