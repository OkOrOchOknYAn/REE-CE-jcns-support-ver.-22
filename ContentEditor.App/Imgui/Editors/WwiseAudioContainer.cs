using System.Text;

namespace ContentEditor.App.ImguiHandling;

internal enum WwiseContainerType
{
    SoundBank,
    Package,
}

internal enum WwiseAudioEntryType
{
    BankMedia,
    StreamedMedia,
    ExternalMedia,
    EmbeddedBank,
}

internal sealed record WwiseAudioEntry(ulong Id, WwiseAudioEntryType Type, string Language, long Offset, int Size);
internal sealed record WwiseHircObject(byte TypeCode, string Type, uint Id)
{
    public ushort? ActionTypeCode { get; init; }
    public uint? TargetId { get; init; }
    public uint[]? EventActionIds { get; init; }
}

internal sealed class WwiseAudioContainer
{
    private static readonly IReadOnlyDictionary<uint, string> LegacyLanguages = new Dictionary<uint, string> {
        [0x00] = "SFX", [0x01] = "Arabic", [0x02] = "Bulgarian", [0x03] = "Chinese(HK)",
        [0x04] = "Chinese(PRC)", [0x05] = "Chinese(Taiwan)", [0x06] = "Czech", [0x07] = "Danish",
        [0x08] = "Dutch", [0x09] = "English(Australia)", [0x0A] = "English(India)", [0x0B] = "English(UK)",
        [0x0C] = "English(US)", [0x0D] = "Finnish", [0x0E] = "French(Canada)", [0x0F] = "French(France)",
        [0x10] = "German", [0x11] = "Greek", [0x12] = "Hebrew", [0x13] = "Hungarian",
        [0x14] = "Indonesian", [0x15] = "Italian", [0x16] = "Japanese", [0x17] = "Korean",
        [0x18] = "Latin", [0x19] = "Norwegian", [0x1A] = "Polish", [0x1B] = "Portuguese(Brazil)",
        [0x1C] = "Portuguese(Portugal)", [0x1D] = "Romanian", [0x1E] = "Russian", [0x1F] = "Slovenian",
        [0x20] = "Spanish(Mexico)", [0x21] = "Spanish(Spain)", [0x22] = "Spanish(US)", [0x23] = "Swedish",
        [0x24] = "Turkish", [0x25] = "Ukrainian", [0x26] = "Vietnamese",
    };

    private static readonly IReadOnlyDictionary<uint, string> HashedLanguages = new Dictionary<uint, string> {
        [393239870] = "SFX", [3254137205] = "Arabic", [4238406668] = "Bulgarian", [218471146] = "Chinese(HK)",
        [3948448560] = "Chinese(PRC)", [2983963595] = "Chinese(Taiwan)", [877555794] = "Czech", [4072223638] = "Danish",
        [353026313] = "Dutch", [144167294] = "English(Australia)", [1103735775] = "English(India)", [550298558] = "English(UK)",
        [684519430] = "English(US)", [50748638] = "Finnish", [1024389618] = "French(Canada)", [323458483] = "French(France)",
        [4290373403] = "German", [4147287991] = "Greek", [919142012] = "Hebrew", [370126848] = "Hungarian",
        [1076167009] = "Indonesian", [1238911111] = "Italian", [2008704848] = "Japanese", [4224429355] = "Japanese(JP)",
        [3391026937] = "Korean", [3647200089] = "Latin", [701323259] = "Norwegian", [559547786] = "Polish",
        [960403217] = "Portuguese(Brazil)", [3928554441] = "Portuguese(Portugal)", [4111048996] = "Romanian", [2577776572] = "Russian",
        [3484397090] = "Slovenian", [3671217401] = "Spanish(Mexico)", [235381821] = "Spanish(Spain)", [4148950150] = "Spanish(US)",
        [771234336] = "Swedish", [4036333791] = "Turkish", [4065424201] = "Ukrainian", [2847887552] = "Vietnamese",
        [3383237639] = "English", [3133094709] = "French", [4039628935] = "Spanish", [577468018] = "Portuguese", [1016554174] = "Chinese",
    };

    public WwiseContainerType Type { get; private init; }
    public uint Version { get; private init; }
    public uint LanguageId { get; private init; }
    public string? LanguageName { get; private init; }
    public uint HircObjectCount { get; private init; }
    public bool HasHircChunk { get; private init; }
    public bool HasMediaIndex { get; private init; }
    public List<WwiseAudioEntry> Entries { get; } = new();
    public List<WwiseHircObject> HircObjects { get; } = new();
    public Dictionary<uint, WwiseHircObject> HircObjectsById { get; } = new();

    public static bool TryDetect(Stream stream, out WwiseContainerType type)
    {
        type = default;
        if (!stream.CanRead || !stream.CanSeek || stream.Length - stream.Position < 4) return false;

        var originalPosition = stream.Position;
        try {
            stream.Position = 0;
            Span<byte> signature = stackalloc byte[4];
            if (stream.Read(signature) != signature.Length) return false;
            if (signature.SequenceEqual("BKHD"u8)) {
                type = WwiseContainerType.SoundBank;
                return true;
            }
            if (signature.SequenceEqual("AKPK"u8)) {
                type = WwiseContainerType.Package;
                return true;
            }
            return false;
        } finally {
            stream.Position = originalPosition;
        }
    }

    public static WwiseAudioContainer Read(Stream source)
    {
        if (!source.CanRead) throw new InvalidDataException("The Wwise file stream is not readable.");
        if (!source.CanSeek) {
            using var memory = new MemoryStream();
            source.CopyTo(memory);
            memory.Position = 0;
            return ReadSeekable(memory);
        }

        var originalPosition = source.Position;
        try {
            return ReadSeekable(source);
        } finally {
            source.Position = originalPosition;
        }
    }

    private static WwiseAudioContainer ReadSeekable(Stream source)
    {
        if (source.Length < 4) throw new InvalidDataException("The Wwise file is shorter than its signature.");
        source.Position = 0;
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        var signature = Encoding.ASCII.GetString(reader.ReadBytes(4));
        return signature switch {
            "BKHD" => ReadSoundBank(reader),
            "AKPK" => ReadPackage(reader),
            _ => throw new InvalidDataException($"Unsupported Wwise signature '{signature}'."),
        };
    }

    private static WwiseAudioContainer ReadSoundBank(BinaryReader reader)
    {
        var stream = reader.BaseStream;
        stream.Position = 0; // ReadSeekable consumed the BKHD signature before dispatching here.
        var media = new List<(uint Id, uint Offset, uint Size)>();
        long dataStart = -1;
        uint dataSize = 0;
        uint version = 0;
        uint languageId = 0;
        uint hircObjects = 0;
        List<WwiseHircObject> logicalObjects = new();
        var hasHircChunk = false;
        var hasMediaIndex = false;

        while (stream.Position + 8 <= stream.Length) {
            var tag = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var chunkSize = reader.ReadUInt32();
            var chunkStart = stream.Position;
            if (chunkSize > stream.Length - chunkStart) {
                throw new InvalidDataException($"Wwise chunk {tag} extends beyond the end of the file.");
            }

            switch (tag) {
                case "BKHD":
                    if (chunkSize >= 4) {
                        version = ReadUInt32At(reader, chunkStart);
                        var languageOffset = version <= 26 ? 16L : 8L;
                        if (chunkSize >= languageOffset + 4) languageId = ReadUInt32At(reader, chunkStart + languageOffset);
                    }
                    break;
                case "DIDX":
                    hasMediaIndex = true;
                    if (chunkSize % 12 != 0) throw new InvalidDataException("The BNK DIDX table has an invalid size.");
                    for (long p = chunkStart; p < chunkStart + chunkSize; p += 12) {
                        media.Add((ReadUInt32At(reader, p), ReadUInt32At(reader, p + 4), ReadUInt32At(reader, p + 8)));
                    }
                    break;
                case "DATA":
                    dataStart = chunkStart;
                    dataSize = chunkSize;
                    break;
                case "HIRC":
                    hasHircChunk = true;
                    if (chunkSize >= 4) {
                        logicalObjects = ReadHircObjects(reader, chunkStart, chunkSize);
                        hircObjects = checked((uint)logicalObjects.Count);
                    }
                    break;
            }

            stream.Position = chunkStart + chunkSize;
        }

        var result = new WwiseAudioContainer {
            Type = WwiseContainerType.SoundBank,
            Version = version,
            LanguageId = languageId,
            LanguageName = ResolveLanguageName(version, languageId),
            HircObjectCount = hircObjects,
            HasHircChunk = hasHircChunk,
            HasMediaIndex = hasMediaIndex,
        };
        result.HircObjects.AddRange(logicalObjects);
        foreach (var item in logicalObjects) result.HircObjectsById.TryAdd(item.Id, item);
        if (media.Count == 0) return result;
        if (dataStart < 0) throw new InvalidDataException("The BNK contains a DIDX table but no DATA chunk.");

        foreach (var item in media) {
            if (item.Offset > dataSize || item.Size > dataSize - item.Offset) {
                throw new InvalidDataException($"Media {item.Id} points outside the BNK DATA chunk.");
            }
            result.Entries.Add(new WwiseAudioEntry(item.Id, WwiseAudioEntryType.BankMedia, "", dataStart + item.Offset, checked((int)item.Size)));
        }
        return result;
    }

    private static string? ResolveLanguageName(uint version, uint languageId)
    {
        var languages = version <= 122 ? LegacyLanguages : HashedLanguages;
        return languages.TryGetValue(languageId, out var name) ? name : null;
    }

    private static List<WwiseHircObject> ReadHircObjects(BinaryReader reader, long chunkStart, uint chunkSize)
    {
        var stream = reader.BaseStream;
        var end = checked(chunkStart + chunkSize);
        stream.Position = chunkStart;
        var count = reader.ReadUInt32();
        if (count > (chunkSize - 4) / 9) throw new InvalidDataException("The BNK HIRC object count exceeds its chunk size.");

        var objects = new List<WwiseHircObject>(checked((int)count));
        for (var i = 0u; i < count; i++) {
            if (stream.Position + 5 > end) throw new InvalidDataException("A BNK HIRC object header is truncated.");
            var typeCode = reader.ReadByte();
            var objectSize = reader.ReadUInt32();
            if (objectSize < 4 || objectSize > end - stream.Position) throw new InvalidDataException("A BNK HIRC object extends beyond its chunk.");
            var id = reader.ReadUInt32();
            var payloadEnd = checked(stream.Position + objectSize - 4);
            ushort? actionTypeCode = null;
            uint? targetId = null;
            uint[]? eventActionIds = null;
            if (typeCode == 3 && objectSize >= 10) {
                actionTypeCode = reader.ReadUInt16();
                targetId = reader.ReadUInt32();
            } else if (typeCode == 4 && objectSize >= 5) {
                var actionCount = reader.ReadByte();
                if (actionCount > (objectSize - 5) / 4) throw new InvalidDataException($"BNK Event {id} has an invalid action list size.");
                eventActionIds = new uint[actionCount];
                for (var actionIndex = 0; actionIndex < eventActionIds.Length; actionIndex++) eventActionIds[actionIndex] = reader.ReadUInt32();
            }
            objects.Add(new WwiseHircObject(typeCode, GetHircTypeName(typeCode), id) {
                ActionTypeCode = actionTypeCode,
                TargetId = targetId,
                EventActionIds = eventActionIds,
            });
            stream.Position = payloadEnd;
        }
        return objects;
    }

    private static string GetHircTypeName(byte typeCode) => typeCode switch {
        1 => "State",
        2 => "Sound",
        3 => "Action",
        4 => "Event",
        5 => "Random / Sequence",
        6 => "Switch Container",
        7 => "Actor-Mixer",
        8 => "Bus",
        9 => "Layer",
        10 => "Music Segment",
        11 => "Music Track",
        12 => "Music Switch",
        13 => "Music Random / Sequence",
        14 => "Dialogue Event",
        _ => $"HIRC type {typeCode}",
    };

    private static WwiseAudioContainer ReadPackage(BinaryReader reader)
    {
        var stream = reader.BaseStream;
        var headerSize = reader.ReadUInt32();
        var version = reader.ReadUInt32();
        var languageSize = reader.ReadUInt32();
        var bankTableSize = reader.ReadUInt32();
        var streamTableSize = reader.ReadUInt32();
        var tableSum = (ulong)languageSize + bankTableSize + streamTableSize;
        uint externalTableSize = 0;
        if (headerSize != tableSum + 16) {
            externalTableSize = reader.ReadUInt32();
            if (headerSize != tableSum + externalTableSize + 20) {
                throw new InvalidDataException("The AKPK table sizes do not match its header; this PCK may use a different or encrypted variant.");
            }
        }

        var languageTable = ReadTableBytes(reader, languageSize);
        var languages = ReadLanguages(languageTable);
        var result = new WwiseAudioContainer { Type = WwiseContainerType.Package, Version = version };
        ReadPackageEntries(reader, bankTableSize, false, WwiseAudioEntryType.EmbeddedBank, languages, stream.Length, result.Entries);
        ReadPackageEntries(reader, streamTableSize, false, WwiseAudioEntryType.StreamedMedia, languages, stream.Length, result.Entries);
        if (externalTableSize > 0) {
            ReadPackageEntries(reader, externalTableSize, true, WwiseAudioEntryType.ExternalMedia, languages, stream.Length, result.Entries);
        }
        return result;
    }

    private static byte[] ReadTableBytes(BinaryReader reader, uint size)
    {
        if (size > reader.BaseStream.Length - reader.BaseStream.Position || size > int.MaxValue) {
            throw new InvalidDataException("A Wwise package table extends beyond the file.");
        }
        var data = reader.ReadBytes((int)size);
        if (data.Length != size) throw new EndOfStreamException();
        return data;
    }

    private static Dictionary<uint, string> ReadLanguages(byte[] table)
    {
        var languages = new Dictionary<uint, string>();
        if (table.Length < 4) return languages;
        var count = BitConverter.ToUInt32(table, 0);
        if (count > (table.Length - 4) / 8) throw new InvalidDataException("The PCK language table is malformed.");
        for (var i = 0; i < count; i++) {
            var nameOffset = BitConverter.ToUInt32(table, 4 + (int)i * 8);
            var id = BitConverter.ToUInt32(table, 8 + (int)i * 8);
            if (nameOffset >= table.Length) continue;
            var start = (int)nameOffset;
            var wide = start + 1 < table.Length && (table[start] == 0 || table[start + 1] == 0);
            var step = wide ? 2 : 1;
            var end = start;
            while (end + step <= table.Length && (table[end] != 0 || (wide && table[end + 1] != 0))) end += step;
            var encoding = wide ? Encoding.Unicode : Encoding.ASCII;
            languages[id] = encoding.GetString(table, start, end - start);
        }
        return languages;
    }

    private static void ReadPackageEntries(BinaryReader reader, uint tableSize, bool wideIds, WwiseAudioEntryType type, Dictionary<uint, string> languages, long fileLength, List<WwiseAudioEntry>? output)
    {
        var stream = reader.BaseStream;
        var end = checked(stream.Position + tableSize);
        if (tableSize < 4) throw new InvalidDataException("A PCK entry table is missing its item count.");
        var count = reader.ReadUInt32();
        var recordSize = wideIds ? 24u : 20u;
        if ((ulong)count * recordSize > tableSize - 4) throw new InvalidDataException("A PCK entry count exceeds its table size.");

        for (var i = 0u; i < count; i++) {
            var id = wideIds ? reader.ReadUInt64() : reader.ReadUInt32();
            var blockSize = reader.ReadUInt32();
            var size = reader.ReadUInt32();
            var startBlock = reader.ReadUInt32();
            var languageId = reader.ReadUInt32();
            var offset = (long)startBlock * Math.Max(blockSize, 1u);
            if (offset < 0 || offset > fileLength || size > fileLength - offset) {
                throw new InvalidDataException($"PCK entry {id} points outside the package.");
            }
            output?.Add(new WwiseAudioEntry(id, type, languages.TryGetValue(languageId, out var language) ? language : languageId.ToString(), offset, checked((int)size)));
        }

        stream.Position = end;
    }

    private static uint ReadUInt32At(BinaryReader reader, long position)
    {
        var originalPosition = reader.BaseStream.Position;
        reader.BaseStream.Position = position;
        var value = reader.ReadUInt32();
        reader.BaseStream.Position = originalPosition;
        return value;
    }
}
