using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Writer;

namespace Fishy.Infrastructure.Implementation;

internal static class PeSectionWriter
{
    internal static byte[] WriteModuleToMemory(ModuleDef module)
    {
        ArgumentNullException.ThrowIfNull(module);
        using var stream = new MemoryStream();
        module.Write(stream, new ModuleWriterOptions(module));
        return stream.ToArray();
    }

    internal static byte[] ReadMethodBody(byte[] image, uint methodRid, string methodIdentity)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(methodIdentity);
        using var stream = new MemoryStream(image, writable: false);
        using var reader = new PEReader(stream);
        var metadata = reader.GetMetadataReader();
        var handle = MetadataTokens.MethodDefinitionHandle(checked((int)methodRid));
        var definition = metadata.GetMethodDefinition(handle);
        if (definition.RelativeVirtualAddress == 0)
            throw new InvalidOperationException($"Method '{methodIdentity}' has no serialized CIL body.");

        return reader.GetMethodBody(definition.RelativeVirtualAddress).GetILBytes() ?? throw new InvalidOperationException($"Could not read the serialized CIL body for '{methodIdentity}'.");
    }

    internal static void EnsureUnsignedInput(string inputPath, string featureName)
    {
        using var stream = File.OpenRead(inputPath);
        using var reader = new PEReader(stream);
        var headers = reader.PEHeaders;
        var corHeader = headers.CorHeader ?? throw new InvalidOperationException($"{featureName} requires a managed PE input.");
        if ((corHeader.Flags & CorFlags.StrongNameSigned) != 0 || corHeader.StrongNameSignatureDirectory.Size > 0)
            throw new InvalidOperationException($"{featureName} cannot preserve a strong-name signature; use an unsigned input assembly.");
        if (headers.PEHeader?.CertificateTableDirectory.Size > 0)
            throw new InvalidOperationException($"{featureName} cannot preserve an Authenticode-signed input assembly.");
    }

    internal static void Append(string outputPath, string sectionName, byte[] payload)
    {
        if (string.IsNullOrWhiteSpace(sectionName) || sectionName.Length > 8 || sectionName.Any(character => character > 0x7F))
            throw new ArgumentException("A PE section name must contain between one and eight ASCII characters.", nameof(sectionName));
        if (payload.Length == 0)
            throw new ArgumentException("A PE section payload cannot be empty.", nameof(payload));

        var image = File.ReadAllBytes(outputPath);
        var peOffset = ReadInt32(image, 0x3C);
        if (peOffset < 0 || ReadUInt32(image, peOffset) != 0x00004550)
            throw new InvalidOperationException("The obfuscator output does not contain a valid PE header.");

        var sectionCountOffset = checked(peOffset + 6);
        var sectionCount = ReadUInt16(image, sectionCountOffset);
        if (sectionCount >= 96)
            throw new InvalidOperationException("The PE image already has the maximum supported number of sections.");

        var optionalHeaderSize = ReadUInt16(image, checked(peOffset + 20));
        var optionalHeaderOffset = checked(peOffset + 24);
        var optionalHeaderEnd = checked(optionalHeaderOffset + optionalHeaderSize);
        if (optionalHeaderEnd > image.Length || optionalHeaderSize < 68)
            throw new InvalidOperationException("The PE optional header is truncated or unsupported.");

        var optionalMagic = ReadUInt16(image, optionalHeaderOffset);
        if (optionalMagic is not (0x10B or 0x20B))
            throw new InvalidOperationException("Only PE32 and PE32+ images are supported.");
        var dataDirectoriesOffset = optionalHeaderOffset + (optionalMagic == 0x20B ? 112 : 96);
        if (ReadUInt32(image, dataDirectoriesOffset + 4 * 8 + 4) != 0)
            throw new InvalidOperationException("The output PE contains an Authenticode certificate table.");

        var sectionAlignment = ReadUInt32(image, optionalHeaderOffset + 32);
        var fileAlignment = ReadUInt32(image, optionalHeaderOffset + 36);
        if (!IsPowerOfTwo(sectionAlignment) || !IsPowerOfTwo(fileAlignment))
            throw new InvalidOperationException("The PE image has invalid section or file alignment values.");

        var sectionTableOffset = optionalHeaderEnd;
        var newHeaderOffset = checked(sectionTableOffset + sectionCount * 40);
        if ((ulong)newHeaderOffset + 40 > ReadUInt32(image, optionalHeaderOffset + 60))
        {
            image = ExpandHeaders(image, peOffset, optionalHeaderOffset, sectionTableOffset, sectionCount, fileAlignment, dataDirectoriesOffset);
            newHeaderOffset = checked(sectionTableOffset + sectionCount * 40);
        }

        ulong maxVirtualEnd = 0;
        for (var index = 0; index < sectionCount; index++)
        {
            var headerOffset = checked(sectionTableOffset + index * 40);
            if (HasSectionName(image, headerOffset, sectionName))
                throw new InvalidOperationException($"The PE image already contains a '{sectionName}' section.");

            var virtualSize = ReadUInt32(image, headerOffset + 8);
            var virtualAddress = ReadUInt32(image, headerOffset + 12);
            var rawSize = ReadUInt32(image, headerOffset + 16);
            maxVirtualEnd = Math.Max(maxVirtualEnd, (ulong)virtualAddress + Math.Max(virtualSize, rawSize));
        }

        var virtualAddressNew = Align(CheckedUInt32(maxVirtualEnd), sectionAlignment);
        var rawPointer = Align(checked((uint)image.Length), fileAlignment);
        var rawSizeNew = Align(checked((uint)payload.Length), fileAlignment);
        var outputLength = checked((int)((ulong)rawPointer + rawSizeNew));
        var output = new byte[outputLength];
        Buffer.BlockCopy(image, 0, output, 0, image.Length);
        Buffer.BlockCopy(payload, 0, output, checked((int)rawPointer), payload.Length);

        WriteUInt16(output, sectionCountOffset, checked((ushort)(sectionCount + 1)));
        Encoding.ASCII.GetBytes(sectionName).CopyTo(output, newHeaderOffset);
        WriteUInt32(output, newHeaderOffset + 8, checked((uint)payload.Length));
        WriteUInt32(output, newHeaderOffset + 12, virtualAddressNew);
        WriteUInt32(output, newHeaderOffset + 16, rawSizeNew);
        WriteUInt32(output, newHeaderOffset + 20, rawPointer);
        WriteUInt32(output, newHeaderOffset + 36, 0x40000040); // initialized, readable data

        var initializedDataOffset = optionalHeaderOffset + 8;
        WriteUInt32(output, initializedDataOffset, checked(ReadUInt32(output, initializedDataOffset) + rawSizeNew));
        var sizeOfImage = Align(checked(virtualAddressNew + checked((uint)payload.Length)), sectionAlignment);
        WriteUInt32(output, optionalHeaderOffset + 56, Math.Max(ReadUInt32(output, optionalHeaderOffset + 56), sizeOfImage));
        WriteUInt32(output, optionalHeaderOffset + 64, 0); // let the loader ignore a stale PE checksum

        ValidatePatchedImage(output, sectionName);
        WriteAtomically(outputPath, output);
    }

    private static byte[] ExpandHeaders(byte[] image, int peOffset, int optionalHeaderOffset, int sectionTableOffset, ushort sectionCount, uint fileAlignment, int dataDirectoriesOffset)
    {
        var oldHeaderSize = ReadUInt32(image, optionalHeaderOffset + 60);
        var requiredHeaderSize = Align(checked((uint)(sectionTableOffset + (sectionCount + 1) * 40)), fileAlignment);
        if (requiredHeaderSize <= oldHeaderSize)
            return image;
        if (oldHeaderSize > image.Length)
            throw new InvalidOperationException("The PE header size is outside the image.");

        var delta = requiredHeaderSize - oldHeaderSize;
        var expanded = new byte[checked(image.Length + (int)delta)];
        Buffer.BlockCopy(image, 0, expanded, 0, checked((int)oldHeaderSize));
        Buffer.BlockCopy(image, checked((int)oldHeaderSize), expanded, checked((int)(oldHeaderSize + delta)), image.Length - checked((int)oldHeaderSize));
        WriteUInt32(expanded, optionalHeaderOffset + 60, requiredHeaderSize);

        var symbolTablePointer = ReadUInt32(expanded, peOffset + 12);
        if (symbolTablePointer >= oldHeaderSize && symbolTablePointer != 0)
            WriteUInt32(expanded, peOffset + 12, checked(symbolTablePointer + delta));

        for (var index = 0; index < sectionCount; index++)
        {
            var sectionHeader = checked(sectionTableOffset + index * 40);
            foreach (var pointerOffset in new[] { sectionHeader + 20, sectionHeader + 24, sectionHeader + 28 })
            {
                var pointer = ReadUInt32(expanded, pointerOffset);
                if (pointer >= oldHeaderSize && pointer != 0)
                    WriteUInt32(expanded, pointerOffset, checked(pointer + delta));
            }
        }

        var debugDirectoryEntry = dataDirectoriesOffset + 6 * 8;
        var debugRva = ReadUInt32(expanded, debugDirectoryEntry);
        var debugSize = ReadUInt32(expanded, debugDirectoryEntry + 4);
        if (debugRva != 0 && debugSize >= 28)
        {
            var oldDebugOffset = RvaToFileOffset(image, sectionTableOffset, sectionCount, debugRva);
            var newDebugOffset = checked(oldDebugOffset + (int)delta);
            for (var offset = 0; offset + 28 <= debugSize; offset += 28)
            {
                var pointerOffset = checked(newDebugOffset + offset + 24);
                var pointer = ReadUInt32(expanded, pointerOffset);
                if (pointer >= oldHeaderSize && pointer != 0)
                    WriteUInt32(expanded, pointerOffset, checked(pointer + delta));
            }
        }

        return expanded;
    }

    private static int RvaToFileOffset(byte[] image, int sectionTableOffset, ushort sectionCount, uint rva)
    {
        for (var index = 0; index < sectionCount; index++)
        {
            var header = checked(sectionTableOffset + index * 40);
            var virtualAddress = ReadUInt32(image, header + 12);
            var rawSize = ReadUInt32(image, header + 16);
            var rawPointer = ReadUInt32(image, header + 20);
            if (rva < virtualAddress || (ulong)rva >= (ulong)virtualAddress + rawSize)
                continue;
            return checked((int)(rawPointer + (rva - virtualAddress)));
        }

        throw new InvalidOperationException("The PE debug directory RVA is not backed by section data.");
    }

    private static void ValidatePatchedImage(byte[] image, string sectionName)
    {
        using var stream = new MemoryStream(image, writable: false);
        using var reader = new PEReader(stream);
        if (reader.PEHeaders.SectionHeaders.All(section => section.Name != sectionName))
            throw new InvalidOperationException($"The PE writer did not recognize the new '{sectionName}' section.");
        using var module = ModuleDefMD.Load(image);
    }

    private static void WriteAtomically(string outputPath, byte[] image)
    {
        var temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, image);
            File.Move(temporaryPath, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static bool HasSectionName(byte[] image, int offset, string name)
    {
        if (offset < 0 || offset > image.Length - 8)
            throw new InvalidOperationException("The PE section table is truncated.");
        for (var index = 0; index < 8; index++)
        {
            var expected = index < name.Length ? (byte)name[index] : (byte)0;
            if (image[offset + index] != expected)
                return false;
        }
        return true;
    }

    private static uint ReadUInt32(byte[] data, int offset)
    {
        if (offset < 0 || offset > data.Length - 4)
            throw new InvalidOperationException("The PE header is truncated.");
        return (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
    }

    private static int ReadInt32(byte[] data, int offset) => unchecked((int)ReadUInt32(data, offset));

    private static ushort ReadUInt16(byte[] data, int offset)
    {
        if (offset < 0 || offset > data.Length - 2)
            throw new InvalidOperationException("The PE header is truncated.");
        return (ushort)(data[offset] | data[offset + 1] << 8);
    }

    private static void WriteUInt32(byte[] data, int offset, uint value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
        data[offset + 2] = (byte)(value >> 16);
        data[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteUInt16(byte[] data, int offset, ushort value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
    }

    private static bool IsPowerOfTwo(uint value) => value != 0 && (value & (value - 1)) == 0;

    private static uint Align(uint value, uint alignment) => checked((value + alignment - 1) & ~(alignment - 1));

    private static uint CheckedUInt32(ulong value) => value > uint.MaxValue ? throw new InvalidOperationException("The PE image has no address space remaining for another section.") : (uint)value;
}
