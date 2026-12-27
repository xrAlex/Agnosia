using System.Buffers.Binary;
using System.Text;
using AlphaOmega.Debug;

namespace Agnosia.Android.Permissions.Apk;

// Reads only the DEX structures needed for diagnostics. No application classes are loaded.
internal static class DexPrivacyReader
{
    internal const int MaxDexBytes = 32 * 1024 * 1024;
    private const int HeaderSize = 112;
    private const int MaxCodeUnits = 16 * 1024 * 1024;

    internal static DexSignals Read(byte[] bytes, IReadOnlySet<string> vpnPackages, CancellationToken cancellationToken,
        string? ownPackage = null, CancellationToken? caller = null, ISet<string>? matchedVpnPackages = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return Read(bytes, bytes.Length, vpnPackages, cancellationToken, ownPackage, caller, matchedVpnPackages);
    }

    internal static DexSignals Read(byte[] bytes, int validLength, IReadOnlySet<string> vpnPackages,
        CancellationToken cancellationToken, string? ownPackage = null, CancellationToken? caller = null,
        ISet<string>? matchedVpnPackages = null) =>
        Read(bytes, validLength, vpnPackages, cancellationToken, out _, ownPackage, caller, matchedVpnPackages);

    internal static DexSignals Read(byte[] bytes, int validLength, IReadOnlySet<string> vpnPackages,
        CancellationToken cancellationToken, out bool inspected, string? ownPackage = null,
        CancellationToken? caller = null, ISet<string>? matchedVpnPackages = null)
    {
        inspected = false;
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(vpnPackages);
        ArgumentOutOfRangeException.ThrowIfNegative(validLength);
        if (validLength > bytes.Length) throw new ArgumentOutOfRangeException(nameof(validLength));
        caller?.ThrowIfCancellationRequested();
        if (cancellationToken.IsCancellationRequested && caller is { IsCancellationRequested: false })
            return DexSignals.Partial | DexSignals.IncompleteDex;
        cancellationToken.ThrowIfCancellationRequested();
        if (validLength is < HeaderSize or > MaxDexBytes)
            return DexSignals.Partial | DexSignals.IncompleteDex;
        if (bytes[0] != 'd' || bytes[1] != 'e' || bytes[2] != 'x' || bytes[3] != '\n' || bytes[7] != 0 ||
            bytes[4] is < (byte)'0' or > (byte)'9' || bytes[5] is < (byte)'0' or > (byte)'9' ||
            bytes[6] is < (byte)'0' or > (byte)'9')
            return DexSignals.Partial | DexSignals.IncompleteDex;
        var version = (bytes[4] - '0') * 100 + (bytes[5] - '0') * 10 + bytes[6] - '0';
        if (version is not (35 or 37 or 38 or 39 or 40))
            return DexSignals.Partial | DexSignals.UnsupportedDex;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(32, 4)) != validLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(36, 4)) != HeaderSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40, 4)) != 0x12345678)
            return DexSignals.Partial | DexSignals.IncompleteDex;

        try
        {
            // The stream is bounded to the actual DEX, including when the caller reuses a larger buffer.
            using var stream = new MemoryStream(bytes, 0, validLength, writable: false, publiclyVisible: false);
            using var dex = new DexFile(new StreamLoader(stream));
            var header = dex.Header;
            if (!header.IsValid || header.file_size != validLength || header.header_size != HeaderSize)
                return DexSignals.Partial | DexSignals.IncompleteDex;

            var reader = new Reader(bytes, validLength, vpnPackages, cancellationToken, caller, ownPackage, matchedVpnPackages);
            try
            {
                var signals = reader.Read();
                caller?.ThrowIfCancellationRequested();
                return cancellationToken.IsCancellationRequested ? signals | DexSignals.Partial | DexSignals.IncompleteDex : signals;
            }
            catch (OperationCanceledException) when (caller is { IsCancellationRequested: false } &&
                                                       cancellationToken.IsCancellationRequested)
            {
                caller.Value.ThrowIfCancellationRequested();
                return reader.Signals | DexSignals.Partial | DexSignals.IncompleteDex;
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException
                                               or OverflowException or EndOfStreamException or IndexOutOfRangeException)
            {
                return reader.Signals | DexSignals.Partial | DexSignals.IncompleteDex;
            }
            finally
            {
                inspected = reader.Inspected;
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException
                                           or OverflowException or EndOfStreamException
                                           or IndexOutOfRangeException)
        {
            return DexSignals.Partial | DexSignals.IncompleteDex;
        }
    }

    private readonly record struct MethodName(string Owner, string Name);
    private enum ValueOrigin
    {
        None,
        NewUrl,
        RemoteUrl,
        RemoteStream,
        RemoteBytes,
        RemoteBuffer,
        NewMemoryLoader,
        NewIntent,
        VpnIntent,
        OwnPackage,
        MethodHandle
    }

    private readonly record struct Constant(string? Text, int? Number, ValueOrigin Origin = ValueOrigin.None);

    private sealed class Reader(byte[] bytes, int validLength, IReadOnlySet<string> vpnPackages, CancellationToken cancellationToken,
        CancellationToken? caller, string? ownPackage, ISet<string>? matchedVpnPackages)
    {
        private readonly Dictionary<uint, string> _strings = [];
        private readonly Dictionary<uint, MethodName> _methods = [];
        private byte[] _callTargets = [];
        // DEX code_item offsets are four-byte aligned. One bit per possible offset avoids
        // a growing hash table with tens of thousands of entries for every large DEX.
        private readonly byte[] _codeOffsets = new byte[(validLength + 31) / 32];
        private byte[] _ownerKinds = [];
        private byte[] _buildFieldKinds = [];
        private int _buildFields;
        private DexSignals? _sdkCaller;
        private DexSignals _methodSignals;
        private uint _classType;
        private int _methodBuildFields;
        private readonly Dictionary<int, Constant> _constants = [];
        private byte[] _targetBits = [];
        private byte[] _payloadBits = [];
        private readonly List<int> _switchPayloads = [];
        private uint _stringCount, _stringOffset, _typeCount, _typeOffset, _methodCount, _methodOffset;
        private uint _fieldCount, _classCount, _classOffset, _protoCount, _protoOffset;
        private uint _fieldOffset;
        private int _remainingCodeUnits = MaxCodeUnits;
        private int _remainingClassMembers = 262_144;
        private int _remainingStringCharacters = 4 * 1024 * 1024;
        private int _remainingHandlerEntries = 262_144;
        private int _remainingSwitchTargets = 262_144;
        private bool _mapRead;
        private uint _handleCount, _handleOffset, _callSiteCount, _callSiteOffset;
        private DexSignals _signals;
        public DexSignals Signals => _signals;
        public bool Inspected { get; private set; }

        private void CheckCancellation()
        {
            caller?.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
        }

        public DexSignals Read()
        {
            _stringCount = U32(56);
            _stringOffset = U32(60);
            _typeCount = U32(64);
            _typeOffset = U32(68);
            _protoCount = U32(72);
            _protoOffset = U32(76);
            _fieldCount = U32(80);
            _fieldOffset = U32(84);
            _methodCount = U32(88);
            _methodOffset = U32(92);
            _classCount = U32(96);
            _classOffset = U32(100);

            CheckTable(_stringCount, _stringOffset, 4, 1_000_000);
            CheckTable(_typeCount, _typeOffset, 4, 65_536);
            CheckTable(_protoCount, _protoOffset, 12, 65_536);
            CheckTable(_fieldCount, U32(84), 8, 65_536);
            CheckTable(_methodCount, _methodOffset, 8, 65_536);
            CheckTable(_classCount, _classOffset, 32, 65_536);
            _callTargets = new byte[_methodCount];
            _ownerKinds = new byte[_typeCount];
            for (uint i = 0; i < _classCount; i++)
            {
                CheckCancellation();
                try
                {
                    var classData = U32(checked((int)(_classOffset + i * 32 + 24)));
                    if (classData == 0) continue;
                    if (classData < HeaderSize) throw new InvalidDataException();
                    _classType = U32(checked((int)(_classOffset + i * 32)));
                    if (_classType >= _typeCount) throw new InvalidDataException();
                    _sdkCaller = null;
                    var position = checked((int)classData);
                    var staticFields = Uleb(ref position);
                    var instanceFields = Uleb(ref position);
                    var directMethods = Uleb(ref position);
                    var virtualMethods = Uleb(ref position);
                    var members = (ulong)staticFields + instanceFields + directMethods + virtualMethods;
                    if ((ulong)staticFields + instanceFields > _fieldCount ||
                        (ulong)directMethods + virtualMethods > _methodCount ||
                        members > (ulong)_remainingClassMembers)
                        throw new InvalidDataException();
                    _remainingClassMembers -= (int)members;
                    SkipFields(ref position, staticFields);
                    SkipFields(ref position, instanceFields);
                    ReadMethods(ref position, directMethods);
                    ReadMethods(ref position, virtualMethods);
                }
                catch (Exception exception) when (exception is InvalidDataException or OverflowException)
                {
                    _signals |= DexSignals.Partial | DexSignals.IncompleteDex;
                }
            }

            // A structurally readable file with no code is a successful inspection too.
            if ((_signals & DexSignals.IncompleteDex) == 0) Inspected = true;
            return _signals;
        }

        private void SkipFields(ref int position, uint count)
        {
            uint index = 0;
            for (uint i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) CheckCancellation();
                index = checked(index + Uleb(ref position));
                if (index >= _fieldCount) throw new InvalidDataException();
                _ = Uleb(ref position);
            }
        }

        private void ReadMethods(ref int position, uint count)
        {
            uint index = 0;
            for (uint i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) CheckCancellation();
                index = checked(index + Uleb(ref position));
                if (index >= _methodCount) throw new InvalidDataException();
                _ = Uleb(ref position); // access_flags
                var code = Uleb(ref position);
                if (code == 0) continue;
                if ((code & 3) != 0 || code < HeaderSize || code >= validLength)
                {
                    _signals |= DexSignals.Partial | DexSignals.IncompleteDex;
                    continue;
                }
                ref var slot = ref _codeOffsets[code >> 5];
                var mask = (byte)(1 << (int)((code >> 2) & 7));
                if ((slot & mask) != 0) continue;
                slot |= mask;
                try
                {
                    ReadCode(checked((int)code));
                }
                catch (Exception exception) when (exception is InvalidDataException or OverflowException)
                {
                    _signals |= DexSignals.Partial | DexSignals.IncompleteDex;
                }
            }
        }

        private void ReadCode(int offset)
        {
            if (offset < HeaderSize || (offset & 3) != 0) throw new InvalidDataException();
            var registers = U16(offset);
            var tries = U16(checked(offset + 6));
            var size = U32(checked(offset + 12));
            if (size > _remainingCodeUnits) throw new InvalidDataException();
            var units = checked((int)size);
            if (units == 0) throw new InvalidDataException();
            var start = checked(offset + 16);
            Ensure(start, checked(units * 2));
            _remainingCodeUnits -= units;

            // Two bits per code unit mark executable instruction starts and branch targets.
            var targetBytes = (units + 3) / 4;
            if (_targetBits.Length < targetBytes) Array.Resize(ref _targetBits, targetBytes);
            _targetBits.AsSpan(0, targetBytes).Clear();
            var payloadBytes = (units + 7) / 8;
            if (_payloadBits.Length < payloadBytes) Array.Resize(ref _payloadBits, payloadBytes);
            _payloadBits.AsSpan(0, payloadBytes).Clear();
            _switchPayloads.Clear();
            var track = true;
            if (tries != 0)
            {
                try
                {
                    ReadHandlerTargets(start, units, tries);
                }
                catch (Exception exception) when (exception is InvalidDataException or OverflowException)
                {
                    track = false;
                    _signals |= DexSignals.Partial | DexSignals.IncompleteDex;
                }
            }
            var nextCheck = 0;
            var inspectArguments = false;
            _methodBuildFields = 0;
            var decodedUnits = 0;
            try
            {
                for (var pc = 0; pc < units;)
                {
                    if (pc >= nextCheck)
                    {
                        CheckCancellation();
                        nextCheck = pc + 1024;
                    }
                    var word = Unit(start, pc);
                    var op = (byte)word;
                    var width = Width(start, pc, units, word);
                    if (width > units - pc) throw new InvalidDataException();
                    if (op == 0 && word != 0)
                    {
                        if ((pc & 1) != 0) throw new InvalidDataException();
                        _payloadBits[pc >> 3] |= (byte)(1 << (pc & 7));
                    }
                    else _targetBits[pc >> 2] |= (byte)(2 << ((pc & 3) * 2));
                    if (op is 0x2b or 0x2c) ReadSwitchTargets(start, pc, units, op);
                    else if (op == 0x28) AddTarget(pc, (sbyte)(word >> 8), units);
                    else if (op == 0x29 || op is >= 0x32 and <= 0x3d)
                        AddTarget(pc, (short)Unit(start, pc + 1), units);
                    else if (op == 0x2a)
                        AddTarget(pc, unchecked((int)(Unit(start, pc + 1) | (uint)Unit(start, pc + 2) << 16)), units);
                    else if (op is >= 0x6e and <= 0x72 or >= 0x74 and <= 0x78)
                    {
                        var range = op >= 0x74;
                        ValidateInvokeRegisters(start, pc, word, range ? word >> 8 : word >> 12, range, registers);
                        inspectArguments |= IsPrivacyCall(Unit(start, pc + 1));
                    }
                    else if (op == 0x62)
                    {
                        // sget-object has no arguments. Record it here without triggering a
                        // second pass over methods that only read Build properties.
                        var kind = BuildFieldKind(Unit(start, pc + 1));
                        if (kind > 1) _methodBuildFields |= 1 << (kind - 2);
                    }
                    else if (op is 0xfe or 0xff)
                    {
                        if (bytes[5] == '3' && bytes[6] < '9') throw new InvalidDataException();
                        var index = Unit(start, pc + 1);
                        if (op == 0xfe) _ = TryMethodHandle(index, out _, out _, out _);
                        else if (index >= _protoCount) throw new InvalidDataException();
                    }
                    else if (op is 0xfa or 0xfb or 0xfc or 0xfd)
                    {
                        if (bytes[5] == '3' && bytes[6] < '8') throw new InvalidDataException();
                        var range = op is 0xfb or 0xfd;
                        ValidateInvokeRegisters(start, pc, word, range ? word >> 8 : word >> 12, range, registers);
                        if (op is 0xfa or 0xfb)
                        {
                            if ((range ? word >> 8 : word >> 12) == 0 || Unit(start, pc + 3) >= _protoCount)
                                throw new InvalidDataException();
                            _ = ResolveMethod(Unit(start, pc + 1));
                        }
                        else if (Unit(start, pc + 1) >= GetCallSiteCount()) throw new InvalidDataException();
                        inspectArguments = true;
                    }
                    // Count actual readable instructions independently of diagnostic signals.
                    // A later malformed instruction must not erase this progress.
                    if (op != 0 || word == 0) Inspected = true;
                    pc += width;
                    decodedUnits = pc;
                }
                for (var i = 0; i < _switchPayloads.Count; i++)
                {
                    if ((i & 1023) == 0) CheckCancellation();
                    var payload = _switchPayloads[i];
                    if ((_payloadBits[payload >> 3] & (1 << (payload & 7))) == 0) throw new InvalidDataException();
                }
                for (var i = 0; i < targetBytes; i++)
                {
                    if ((i & 8191) == 0) CheckCancellation();
                    if ((_targetBits[i] & 0x55 & ~((_targetBits[i] & 0xaa) >> 1)) != 0)
                        throw new InvalidDataException();
                }

            }
            catch (Exception exception) when (exception is InvalidDataException or OverflowException)
            {
                // Preserve evidence from the readable prefix. Without a complete
                // control-flow map, do not infer arguments or object flow.
                _signals |= DexSignals.Partial | DexSignals.IncompleteDex;
                track = false;
                units = decodedUnits;
            }

            // Most methods never call a monitored API. Avoid decoding all their
            // literals, register moves and unrelated method names a second time.
            if (track && _methodBuildFields != 0)
            {
                _buildFields |= _methodBuildFields;
                if ((_buildFields & (_buildFields - 1)) != 0) _signals |= DexSignals.DeviceCharacteristics;
            }
            if (!inspectArguments) return;
            _methodSignals = DexSignals.None;
            var constants = _constants;
            constants.Clear();
            Span<int> overwritten = stackalloc int[64];
            Constant pending = default;
            nextCheck = 0;
            for (var pc = 0; pc < units;)
            {
                if (pc >= nextCheck)
                {
                    CheckCancellation();
                    nextCheck = pc + 1024;
                }
                var isTarget = (_targetBits[pc >> 2] & (1 << ((pc & 3) * 2))) != 0;
                if (isTarget) constants.Clear();
                var word = Unit(start, pc);
                var op = (byte)word;
                var high = word >> 8;
                var width = Width(start, pc, units, word);
                var result = isTarget ? default : pending;
                pending = default;
                if (op is >= 0x6e and <= 0x72 or >= 0x74 and <= 0x78)
                {
                    var methodIndex = Unit(start, pc + 1);
                    var method = ResolveMethod(methodIndex);
                    var isStatic = op is 0x71 or 0x77;
                    var range = op >= 0x74;
                    var count = range ? high : high >> 4;
                    var argumentIndex = isStatic ? 0 : 1;
                    var value = ReadArgument(start, pc, word, count, range, argumentIndex, registers, constants);
                    var second = ReadArgument(start, pc, word, count, range, argumentIndex + 1, registers, constants);
                    Record(method, op, value, second);
                    if (!track || !TrackFlow(methodIndex, method, op, start, pc, word, count, range,
                            registers, constants, out pending))
                    {
                        // Invoke leaves caller registers unchanged. Preserve immutable
                        // literals, while discarding object-flow facts that may change.
                        var overwrittenCount = 0;
                        foreach (var pair in constants)
                            if (pair.Value.Origin is not (ValueOrigin.None or ValueOrigin.MethodHandle))
                                overwritten[overwrittenCount++] = pair.Key;
                        foreach (var register in overwritten[..overwrittenCount]) constants.Remove(register);
                    }
                }
                else if (op is 0xfa or 0xfb or 0xfc or 0xfd)
                {
                    var range = op is 0xfb or 0xfd;
                    var count = range ? high : high >> 4;
                    if (op is 0xfa or 0xfb)
                    {
                        var call = ResolveMethod(Unit(start, pc + 1));
                        var receiver = ReadArgument(start, pc, word, count, range, 0, registers, constants);
                        if (track && call.Owner == "Ljava/lang/invoke/MethodHandle;" &&
                            call.Name is "invoke" or "invokeExact" &&
                            receiver.Origin == ValueOrigin.MethodHandle && receiver.Number is int handle &&
                            TryMethodHandle((uint)handle, out var target, out var targetOp, out var hasReceiver))
                        {
                            var argumentIndex = hasReceiver ? 2 : 1;
                            var value = ReadArgument(start, pc, word, count, range, argumentIndex, registers, constants);
                            var second = ReadArgument(start, pc, word, count, range, argumentIndex + 1, registers, constants);
                            Record(ResolveMethod(target), targetOp, value, second);
                        }
                        else _signals |= DexSignals.Partial | DexSignals.UnresolvedDynamicCall;
                    }
                    else ReadCustomCall(Unit(start, pc + 1));
                    constants.Clear();
                }
                else if (track && op == 0xfe)
                {
                    var handle = Unit(start, pc + 1);
                    _ = TryMethodHandle(handle, out _, out _, out _);
                    Set(constants, high, new Constant(null, handle, ValueOrigin.MethodHandle), registers);
                }
                else if (track && op == 0x22)
                {
                    var type = Type(Unit(start, pc + 1));
                    constants.Remove(high);
                    if (type == "Ljava/net/URL;")
                        Set(constants, high, new Constant(null, null, ValueOrigin.NewUrl), registers);
                    else if (type == "Ldalvik/system/InMemoryDexClassLoader;")
                        Set(constants, high, new Constant(null, null, ValueOrigin.NewMemoryLoader), registers);
                    else if (type == "Landroid/content/Intent;")
                        Set(constants, high, new Constant(null, null, ValueOrigin.NewIntent), registers);
                }
                else if (track && op == 0x62)
                {
                    constants.Remove(high);
                }
                else if (track && op == 0x0c)
                {
                    constants.Remove(high);
                    if (result.Origin != ValueOrigin.None) Set(constants, high, result, registers);
                }
                else if (track && op is 0x1a or 0x1b)
                {
                    var stringIndex = op == 0x1a ? Unit(start, pc + 1)
                        : Unit(start, pc + 1) | (uint)Unit(start, pc + 2) << 16;
                    Set(constants, high, new Constant(String(stringIndex), null), registers);
                }
                else if (track && op is >= 0x12 and <= 0x15)
                {
                    var reg = op == 0x12 ? high & 0xf : high;
                    var number = op switch
                    {
                        0x12 => (short)((short)(word & 0xf000) >> 12),
                        0x13 => (short)Unit(start, pc + 1),
                        0x14 => unchecked((int)(Unit(start, pc + 1) | (uint)Unit(start, pc + 2) << 16)),
                        _ => unchecked((int)((uint)Unit(start, pc + 1) << 16))
                    };
                    Set(constants, reg, new Constant(null, number), registers);
                }
                else if (track && op is 0x01 or 0x02 or 0x03 or 0x07 or 0x08 or 0x09)
                {
                    var format = op >= 0x07 ? op - 0x06 : op;
                    var dest = format == 1 ? high & 0xf : format == 2 ? high : Unit(start, pc + 1);
                    var source = format == 1 ? high >> 4 : format == 2 ? Unit(start, pc + 1) : Unit(start, pc + 2);
                    var found = constants.TryGetValue(source, out var value);
                    constants.Remove(dest);
                    if (found && (op >= 0x07 ? value.Text is not null || value.Origin != ValueOrigin.None : value.Number is not null && value.Origin == ValueOrigin.None))
                        Set(constants, dest, value, registers);
                }
                else if (op is 0x2b or 0x2c or >= 0x32 and <= 0x3d)
                {
                    // Conditional branches preserve registers on the fall-through path.
                    // Every taken target starts with a fresh set of facts.
                }
                else if (op != 0 || high != 0)
                {
                    // An unmodelled instruction could change any tracked register.
                    constants.Clear();
                }

                pc += width;
            }
            const DexSignals identifiers = DexSignals.DeviceId | DexSignals.AndroidId | DexSignals.AdvertisingId;
            if ((_methodSignals & DexSignals.PackageList) != 0 && (_methodSignals & identifiers) != 0)
                _signals |= DexSignals.InventoryWithIdentifier;
            if ((_methodSignals & (DexSignals.WifiIdentity | DexSignals.ProxyLookup)) != 0 &&
                (_methodSignals & DexSignals.VpnTransport) != 0)
                _signals |= DexSignals.NetworkChecks;
            if (track && (_methodSignals & identifiers) != 0 && (_methodBuildFields & (_methodBuildFields - 1)) != 0)
                _signals |= DexSignals.DeviceProfile;
        }

        private void ReadSwitchTargets(int start, int pc, int units, byte op)
        {
            var delta = unchecked((int)(Unit(start, pc + 1) | (uint)Unit(start, pc + 2) << 16));
            var payloadLong = (long)pc + delta;
            if (payloadLong < 0 || payloadLong >= units || (payloadLong & 1) != 0)
                throw new InvalidDataException();
            var payload = (int)payloadLong;
            if (units - payload < 2 || Unit(start, payload) != (op == 0x2b ? 0x0100 : 0x0200))
                throw new InvalidDataException();
            var count = Unit(start, payload + 1);
            var width = op == 0x2b ? 4L + 2L * count : 2L + 4L * count;
            if (width > units - payload || count + 1 > _remainingSwitchTargets) throw new InvalidDataException();
            _remainingSwitchTargets -= count + 1;
            _switchPayloads.Add(payload);
            var targets = op == 0x2b ? payload + 4 : payload + 2 + count * 2;
            var previousKey = 0;
            for (var i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) CheckCancellation();
                if (op == 0x2c)
                {
                    var keyOffset = payload + 2 + i * 2;
                    var key = unchecked((int)(Unit(start, keyOffset) | (uint)Unit(start, keyOffset + 1) << 16));
                    if (i != 0 && key <= previousKey) throw new InvalidDataException();
                    previousKey = key;
                }
                var target = unchecked((int)(Unit(start, targets + i * 2) |
                                              (uint)Unit(start, targets + i * 2 + 1) << 16));
                AddTarget(pc, target, units);
            }
        }

        private uint GetCallSiteCount()
        {
            ReadDynamicMap();
            return _callSiteCount;
        }

        private void ReadDynamicMap()
        {
            if (_mapRead) return;
            var map = checked((int)U32(52));
            if (map < HeaderSize || (map & 3) != 0) throw new InvalidDataException();
            var count = U32(map);
            if (count > 4096) throw new InvalidDataException();
            Ensure(checked(map + 4), checked((int)count * 12));
            var foundHandles = false;
            var foundSites = false;
            for (var i = 0; i < count; i++)
            {
                var item = checked(map + 4 + i * 12);
                var type = U16(item);
                if (type is not (0x0007 or 0x0008)) continue;
                if (U16(item + 2) != 0) throw new InvalidDataException();
                var size = U32(item + 4);
                var offset = U32(item + 8);
                if (size > 65_536 || offset < HeaderSize || (offset & 3) != 0)
                    throw new InvalidDataException();
                Ensure(checked((int)offset), checked((int)size * (type == 0x0007 ? 4 : 8)));
                if (type == 0x0007)
                {
                    if (foundSites) throw new InvalidDataException();
                    foundSites = true;
                    _callSiteCount = size;
                    _callSiteOffset = offset;
                }
                else
                {
                    if (foundHandles) throw new InvalidDataException();
                    foundHandles = true;
                    _handleCount = size;
                    _handleOffset = offset;
                }
            }
            _mapRead = true;
        }

        private bool TryMethodHandle(uint index, out uint target, out byte op, out bool hasReceiver)
        {
            ReadDynamicMap();
            target = 0;
            op = 0;
            hasReceiver = false;
            if (index >= _handleCount) throw new InvalidDataException();
            var offset = checked((int)(_handleOffset + index * 8));
            var kind = U16(offset);
            if (U16(offset + 2) != 0 || U16(offset + 6) != 0 || kind > 8)
                throw new InvalidDataException();
            target = U16(offset + 4);
            if (kind < 4)
            {
                if (target >= _fieldCount) throw new InvalidDataException();
                return false;
            }
            if (target >= _methodCount) throw new InvalidDataException();
            hasReceiver = kind is 5 or 7 or 8;
            op = kind switch
            {
                4 => 0x71,
                5 => 0x6e,
                6 or 7 => 0x70,
                8 => 0x72,
                _ => throw new InvalidDataException()
            };
            return true;
        }

        private uint EncodedIndex(ref int offset, byte type, uint count)
        {
            Ensure(offset, 1);
            var header = bytes[offset++];
            var width = (header >> 5) + 1;
            if ((header & 0x1f) != type || width > 4) throw new InvalidDataException();
            Ensure(offset, width);
            uint value = 0;
            for (var i = 0; i < width; i++) value |= (uint)bytes[offset++] << (i * 8);
            if (value >= count) throw new InvalidDataException();
            return value;
        }

        private void ReadCustomCall(uint index)
        {
            ReadDynamicMap();
            if (index >= _callSiteCount) throw new InvalidDataException();
            var offset = checked((int)U32(checked((int)(_callSiteOffset + index * 4))));
            if (offset < HeaderSize) throw new InvalidDataException();
            var count = Uleb(ref offset);
            if (count < 3) throw new InvalidDataException();
            var bootstrap = EncodedIndex(ref offset, 0x16, _handleCount);
            _ = EncodedIndex(ref offset, 0x17, _stringCount);
            _ = EncodedIndex(ref offset, 0x15, _protoCount);
            if (!TryMethodHandle(bootstrap, out var bootstrapMethod, out var bootstrapOp, out _) || bootstrapOp != 0x71)
                throw new InvalidDataException();
            var method = ResolveMethod(bootstrapMethod);
            if (method.Owner == "Ljava/lang/invoke/StringConcatFactory;" &&
                method.Name is "makeConcat" or "makeConcatWithConstants") return;
            if (method.Owner == "Ljava/lang/invoke/LambdaMetafactory;" &&
                method.Name is "metafactory" or "altMetafactory")
            {
                if (count < 6) throw new InvalidDataException();
                _ = EncodedIndex(ref offset, 0x15, _protoCount);
                var implementation = EncodedIndex(ref offset, 0x16, _handleCount);
                _ = EncodedIndex(ref offset, 0x15, _protoCount);
                if (TryMethodHandle(implementation, out var target, out var op, out _))
                {
                    // The implementation is a referenced target. Captured arguments
                    // cannot be inferred from the call-site factory instruction.
                    // A reference alone must not establish a same-method combination.
                    var methodSignals = _methodSignals;
                    Record(ResolveMethod(target), op, default, default);
                    _methodSignals = methodSignals;
                    return;
                }
            }
            _signals |= DexSignals.Partial | DexSignals.UnresolvedDynamicCall;
        }

        private Constant ReadArgument(int start, int pc, ushort word, int count, bool range, int index,
            int registers, Dictionary<int, Constant> constants)
        {
            var register = InvokeRegister(start, pc, word, count, range, index);
            return register >= 0 && register < registers && constants.TryGetValue(register, out var value)
                ? value : default;
        }

        private int InvokeRegister(int start, int pc, ushort word, int count, bool range, int index)
        {
            if (index >= count || index >= 5 && !range) return -1;
            return range ? Unit(start, pc + 2) + index
                : index == 4 ? (word >> 8) & 0xf
                : (Unit(start, pc + 2) >> (index * 4)) & 0xf;
        }

        private void ValidateInvokeRegisters(int start, int pc, ushort word, int count, bool range, int registers)
        {
            if (range)
            {
                if (Unit(start, pc + 2) + count > registers) throw new InvalidDataException();
                return;
            }
            if (count > 5) throw new InvalidDataException();
            for (var index = 0; index < count; index++)
            {
                var register = InvokeRegister(start, pc, word, count, range, index);
                if (register < 0 || register >= registers) throw new InvalidDataException();
            }
        }

        private bool TrackFlow(uint methodIndex, MethodName method, byte op, int start, int pc, ushort word,
            int count, bool range, int registers, Dictionary<int, Constant> values, out Constant result)
        {
            result = default;
            var (owner, name) = method;
            var receiver = ReadArgument(start, pc, word, count, range, 0, registers, values);
            var argument = ReadArgument(start, pc, word, count, range, 1, registers, values);
            var direct = op is 0x70 or 0x76;
            var virtualCall = op is 0x6e or 0x74;
            var staticCall = op is 0x71 or 0x77;

            // Follow one straight-line path through specific framework calls only.
            // Any unrecognized instruction or call discards the tracked values.
            if (virtualCall && count == 1 &&
                owner is "Landroid/content/Context;" or "Landroid/content/ContextWrapper;" or
                    "Landroid/app/Activity;" or "Landroid/app/Application;" &&
                name == "getPackageName" && HasPrototype(methodIndex, "Ljava/lang/String;", []))
            {
                result = new Constant(null, null, ValueOrigin.OwnPackage);
                return true;
            }
            if (direct && count == 2 && owner == "Landroid/content/Intent;" && name == "<init>" &&
                receiver.Origin == ValueOrigin.NewIntent && argument.Text == "android.net.VpnService" &&
                HasPrototype(methodIndex, "V", ["Ljava/lang/String;"]))
            {
                var register = InvokeRegister(start, pc, word, count, range, 0);
                Set(values, register, new Constant(null, null, ValueOrigin.VpnIntent), registers);
                return true;
            }
            if (direct && count == 2 && owner == "Ljava/net/URL;" && name == "<init>" &&
                receiver.Origin == ValueOrigin.NewUrl && IsRemoteUrl(argument.Text) &&
                HasPrototype(methodIndex, "V", ["Ljava/lang/String;"]))
            {
                var register = InvokeRegister(start, pc, word, count, range, 0);
                Set(values, register, new Constant(null, null, ValueOrigin.RemoteUrl), registers);
                return true;
            }
            if (virtualCall && count == 1 && owner == "Ljava/net/URL;" && name == "openStream" &&
                receiver.Origin == ValueOrigin.RemoteUrl && HasPrototype(methodIndex, "Ljava/io/InputStream;", []))
            {
                result = new Constant(null, null, ValueOrigin.RemoteStream);
                return true;
            }
            if (virtualCall && count == 1 && owner == "Ljava/io/InputStream;" && name == "readAllBytes" &&
                receiver.Origin == ValueOrigin.RemoteStream && HasPrototype(methodIndex, "[B", []))
            {
                result = new Constant(null, null, ValueOrigin.RemoteBytes);
                return true;
            }
            if (staticCall && count == 1 && owner == "Ljava/nio/ByteBuffer;" && name == "wrap" &&
                receiver.Origin == ValueOrigin.RemoteBytes &&
                HasPrototype(methodIndex, "Ljava/nio/ByteBuffer;", ["[B"]))
            {
                result = new Constant(null, null, ValueOrigin.RemoteBuffer);
                return true;
            }
            if (direct && count == 3 && owner == "Ldalvik/system/InMemoryDexClassLoader;" && name == "<init>" &&
                receiver.Origin == ValueOrigin.NewMemoryLoader && argument.Origin == ValueOrigin.RemoteBuffer &&
                HasPrototype(methodIndex, "V", ["Ljava/nio/ByteBuffer;", "Ljava/lang/ClassLoader;"]))
            {
                _signals |= DexSignals.RemoteCode;
                return true;
            }
            return false;
        }

        private static bool IsRemoteUrl(string? value) =>
            value is not null && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.Host.Length > 0 && !uri.IsLoopback;

        private bool HasPrototype(uint methodIndex, string returnType, ReadOnlySpan<string> parameters)
        {
            var methodOffset = checked((int)(_methodOffset + methodIndex * 8));
            var prototype = U16(methodOffset + 2);
            if (prototype >= _protoCount) throw new InvalidDataException();
            var offset = checked((int)(_protoOffset + prototype * 12));
            if (Type(U32(offset + 4)) != returnType) return false;
            var list = U32(offset + 8);
            if (list == 0) return parameters.Length == 0;
            var position = checked((int)list);
            if (U32(position) != parameters.Length) return false;
            Ensure(checked(position + 4), checked(parameters.Length * 2));
            for (var index = 0; index < parameters.Length; index++)
                if (Type(U16(position + 4 + index * 2)) != parameters[index]) return false;
            return true;
        }

        private string Type(uint index)
        {
            if (index >= _typeCount) throw new InvalidDataException();
            return String(U32(checked((int)(_typeOffset + index * 4))));
        }

        private byte BuildFieldKind(ushort index)
        {
            if (index >= _fieldCount) throw new InvalidDataException();
            if (_buildFieldKinds.Length == 0) _buildFieldKinds = new byte[_fieldCount];
            ref var kind = ref _buildFieldKinds[index];
            if (kind != 0) return kind;
            var offset = checked((int)(_fieldOffset + index * 8));
            var owner = U16(offset);
            if (owner >= _typeCount) throw new InvalidDataException();
            var descriptor = U32(checked((int)(_typeOffset + owner * 4)));
            kind = 1;
            if (!Ascii(descriptor).SequenceEqual("Landroid/os/Build;"u8)) return kind;
            kind = String(U32(offset + 4)) switch
            {
                "MANUFACTURER" => 2,
                "MODEL" => 3,
                "BRAND" => 4,
                "DEVICE" => 5,
                "PRODUCT" => 6,
                "HARDWARE" => 7,
                _ => 1
            };
            return kind;
        }

        private DexSignals SdkCaller(uint type)
        {
            if (type >= _typeCount) throw new InvalidDataException();
            var name = Ascii(U32(checked((int)(_typeOffset + type * 4))));
            if (name.StartsWith("Lcom/google/firebase/analytics/"u8)) return DexSignals.Firebase;
            if (name.StartsWith("Lcom/appsflyer/"u8)) return DexSignals.AppsFlyer;
            if (name.StartsWith("Lcom/adjust/"u8)) return DexSignals.Adjust;
            if (name.StartsWith("Lio/appmetrica/"u8) || name.StartsWith("Lcom/yandex/metrica/"u8))
                return DexSignals.AppMetrica;
            if (name.StartsWith("Lcom/amplitude/"u8)) return DexSignals.Amplitude;
            if (name.StartsWith("Lcom/mixpanel/"u8)) return DexSignals.Mixpanel;
            if (name.StartsWith("Lcom/my/tracker/"u8)) return DexSignals.MyTracker;
            return DexSignals.None;
        }

        private void MarkMethodSignal(DexSignals signal)
        {
            _signals |= signal;
            _methodSignals |= signal;
        }

        private static bool IsPackageName(string? value)
        {
            if (value is null || value.Length is < 3 or > 255) return false;
            var dot = false;
            var segmentStart = true;
            foreach (var c in value)
            {
                if (c == '.')
                {
                    if (segmentStart) return false;
                    dot = true;
                    segmentStart = true;
                }
                else
                {
                    if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' ||
                          !segmentStart && c is >= '0' and <= '9')) return false;
                    segmentStart = false;
                }
            }
            return dot && !segmentStart;
        }

        private void Record(MethodName method, byte op, Constant argument, Constant secondArgument)
        {
            var (owner, name) = method;
            var instanceCall = op is 0x6e or 0x72 or 0x74 or 0x78;
            var staticCall = op is 0x71 or 0x77;
            var directCall = op is 0x70 or 0x76;
            if (instanceCall && (owner == "Landroid/content/pm/PackageManager;" ||
                owner == "Landroid/app/ApplicationPackageManager;"))
            {
                if (name is "getInstalledPackages" or "getInstalledApplications" or "getPackagesHoldingPermissions")
                    MarkMethodSignal(DexSignals.PackageList);
                if (name is "getPackageInfo" or "getApplicationInfo" or "getLaunchIntentForPackage" or
                    "getPackageUid" or "getInstallSourceInfo" or "getInstallerPackageName" or
                    "getLeanbackLaunchIntentForPackage" or "getLaunchIntentSenderForPackage")
                {
                    if (argument.Origin == ValueOrigin.OwnPackage ||
                        ownPackage is not null && argument.Text == ownPackage) return;
                    // Looking up a launch intent is ordinary app navigation. A known
                    // VPN target remains relevant even when opened through its intent.
                    if (name is "getLaunchIntentForPackage" or "getLeanbackLaunchIntentForPackage" or
                        "getLaunchIntentSenderForPackage" or "getInstallSourceInfo" or "getInstallerPackageName" &&
                        (argument.Text is not { } launchTarget || !vpnPackages.Contains(launchTarget))) return;
                    _signals |= DexSignals.PackageLookup;
                    if (argument.Text is { } package && vpnPackages.Contains(package))
                    {
                        _signals |= DexSignals.VpnLookup;
                        if (matchedVpnPackages is { Count: < 64 }) matchedVpnPackages.Add(package);
                    }
                    else if (IsPackageName(argument.Text))
                        _signals |= DexSignals.KnownPackageLookup;
                }
                if (name == "queryIntentServices" && argument.Origin == ValueOrigin.VpnIntent)
                    _signals |= DexSignals.VpnServiceLookup;
            }
            if (instanceCall && owner == "Landroid/net/NetworkCapabilities;" && name == "hasTransport" && argument.Number == 4)
                MarkMethodSignal(DexSignals.VpnTransport);
            if (instanceCall && owner == "Landroid/net/NetworkCapabilities;" && name == "hasCapability" && argument.Number == 15)
                MarkMethodSignal(DexSignals.VpnTransport);
            if (directCall && (owner is "Ldalvik/system/DexClassLoader;" or "Ldalvik/system/InMemoryDexClassLoader;") && name == "<init>"
                || staticCall && owner == "Ldalvik/system/DexFile;" && name == "loadDex")
                _signals |= DexSignals.DynamicCode;
            if (instanceCall && owner == "Landroid/webkit/WebView;" && name == "addJavascriptInterface")
                _signals |= DexSignals.WebBridge;
            if (instanceCall && owner == "Landroid/app/usage/UsageStatsManager;" &&
                name is "queryUsageStats" or "queryEvents" or "queryAndAggregateUsageStats")
                _signals |= DexSignals.UsageHistory;
            if (instanceCall && owner == "Landroid/telephony/TelephonyManager;" &&
                name is "getDeviceId" or "getImei" or "getMeid" or "getSubscriberId" or "getSimSerialNumber")
                MarkMethodSignal(DexSignals.DeviceId);
            if (staticCall && owner == "Landroid/provider/Settings$Secure;" && name == "getString" && secondArgument.Text == "android_id")
                MarkMethodSignal(DexSignals.AndroidId);
            if (staticCall && owner == "Lcom/google/android/gms/ads/identifier/AdvertisingIdClient;" && name == "getAdvertisingIdInfo")
                MarkMethodSignal(DexSignals.AdvertisingId);
            if (instanceCall && owner == "Landroid/content/ClipboardManager;" && name is "getPrimaryClip" or "getText"
                || instanceCall && owner == "Landroid/text/ClipboardManager;" && name == "getText")
                _signals |= DexSignals.ClipboardRead;
            if (instanceCall && owner == "Landroid/view/inputmethod/InputMethodManager;" && name == "getCurrentInputMethodInfo")
                _signals |= DexSignals.KeyboardLookup;
            if (instanceCall && owner == "Landroid/view/accessibility/AccessibilityManager;" &&
                name == "getEnabledAccessibilityServiceList")
                _signals |= DexSignals.AccessibilityLookup;
            if (instanceCall && owner == "Landroid/net/wifi/WifiInfo;" && name is "getSSID" or "getBSSID")
                MarkMethodSignal(DexSignals.WifiIdentity);
            if (instanceCall && (owner == "Landroid/net/ConnectivityManager;" && name == "getDefaultProxy" ||
                                 owner == "Landroid/net/LinkProperties;" && name == "getHttpProxy") ||
                staticCall && owner == "Ljava/lang/System;" && name == "getProperty" &&
                argument.Text is "http.proxyHost" or "https.proxyHost" or "socksProxyHost")
                MarkMethodSignal(DexSignals.ProxyLookup);
            if (staticCall && owner == "Landroid/provider/Settings$Secure;" && name == "getString")
            {
                if (secondArgument.Text == "default_input_method") _signals |= DexSignals.KeyboardLookup;
                if (secondArgument.Text == "enabled_accessibility_services") _signals |= DexSignals.AccessibilityLookup;
            }
            if (staticCall && owner == "Landroid/provider/Settings$Global;")
            {
                if (name == "getInt" && secondArgument.Text == "development_settings_enabled") _signals |= DexSignals.DeveloperSettings;
                if (name == "getString" && secondArgument.Text == "http_proxy") MarkMethodSignal(DexSignals.ProxyLookup);
            }
            var provider = (owner, name, instanceCall, staticCall) switch
            {
                ("Lcom/google/firebase/analytics/FirebaseAnalytics;", "logEvent", true, _) => DexSignals.Firebase,
                ("Lcom/appsflyer/AppsFlyerLib;", "logEvent" or "start" or "init", true, _) => DexSignals.AppsFlyer,
                ("Lcom/adjust/sdk/Adjust;", "trackEvent" or "onCreate" or "initSdk", _, true) => DexSignals.Adjust,
                ("Lio/appmetrica/analytics/AppMetrica;" or "Lcom/yandex/metrica/YandexMetrica;",
                    "reportEvent" or "activate", _, true) => DexSignals.AppMetrica,
                ("Lcom/amplitude/android/Amplitude;", "track", true, _) => DexSignals.Amplitude,
                ("Lcom/amplitude/api/AmplitudeClient;", "logEvent", true, _) => DexSignals.Amplitude,
                ("Lcom/mixpanel/android/mpmetrics/MixpanelAPI;", "track", true, _) => DexSignals.Mixpanel,
                ("Lcom/my/tracker/MyTracker;", "initTracker" or "trackLoginEvent", _, true) => DexSignals.MyTracker,
                _ => DexSignals.None
            };
            if (provider != DexSignals.None)
            {
                _sdkCaller ??= SdkCaller(_classType);
                if (provider != _sdkCaller.Value) _signals |= provider | DexSignals.Analytics;
            }
        }

        private bool IsPrivacyCall(ushort index)
        {
            if (index >= _methodCount) throw new InvalidDataException();
            ref var state = ref _callTargets[index];
            if (state != 0) return state == 2;
            var offset = checked((int)(_methodOffset + index * 8));
            if (U32(offset + 4) >= _stringCount) throw new InvalidDataException();
            var owner = U16(offset);
            if (owner >= _typeCount) throw new InvalidDataException();
            ref var kind = ref _ownerKinds[owner];
            if (kind == 0)
            {
                // Resolve each owner once directly in the bounded DEX. Only materialize strings
                // for calls in the much smaller set of methods that need argument tracking.
                var descriptor = U32(checked((int)(_typeOffset + owner * 4)));
                var name = Ascii(descriptor);
                kind = name.SequenceEqual("Ljava/lang/System;"u8) ? (byte)3 :
                    IsRelevantOwner(name) ? (byte)2 : (byte)1;
            }
            // Array copies, clocks and identityHashCode are common in almost every APK.
            // Only getProperty can reveal proxy configuration.
            state = kind == 3 ? (Ascii(U32(offset + 4)).SequenceEqual("getProperty"u8) ? (byte)2 : (byte)1) : kind;
            return state == 2;
        }

        private static bool IsRelevantOwner(ReadOnlySpan<byte> name) =>
            name.SequenceEqual("Landroid/content/pm/PackageManager;"u8) ||
            name.SequenceEqual("Landroid/app/ApplicationPackageManager;"u8) ||
            name.SequenceEqual("Landroid/net/NetworkCapabilities;"u8) ||
            name.SequenceEqual("Landroid/webkit/WebView;"u8) ||
            name.SequenceEqual("Landroid/app/usage/UsageStatsManager;"u8) ||
            name.SequenceEqual("Landroid/telephony/TelephonyManager;"u8) ||
            name.SequenceEqual("Landroid/provider/Settings$Secure;"u8) ||
            name.SequenceEqual("Landroid/provider/Settings$Global;"u8) ||
            name.SequenceEqual("Landroid/content/ClipboardManager;"u8) ||
            name.SequenceEqual("Landroid/text/ClipboardManager;"u8) ||
            name.SequenceEqual("Landroid/view/inputmethod/InputMethodManager;"u8) ||
            name.SequenceEqual("Landroid/view/accessibility/AccessibilityManager;"u8) ||
            name.SequenceEqual("Landroid/net/wifi/WifiInfo;"u8) ||
            name.SequenceEqual("Landroid/net/ConnectivityManager;"u8) ||
            name.SequenceEqual("Landroid/net/LinkProperties;"u8) ||
            name.SequenceEqual("Ldalvik/system/DexFile;"u8) ||
            name.SequenceEqual("Ldalvik/system/DexClassLoader;"u8) ||
            name.SequenceEqual("Ldalvik/system/InMemoryDexClassLoader;"u8) ||
            name.SequenceEqual("Lcom/google/android/gms/ads/identifier/AdvertisingIdClient;"u8) ||
            name.SequenceEqual("Lcom/google/firebase/analytics/FirebaseAnalytics;"u8) ||
            name.SequenceEqual("Lcom/appsflyer/AppsFlyerLib;"u8) ||
            name.SequenceEqual("Lio/appmetrica/analytics/AppMetrica;"u8) ||
            name.SequenceEqual("Lcom/yandex/metrica/YandexMetrica;"u8) ||
            name.SequenceEqual("Lcom/amplitude/android/Amplitude;"u8) ||
            name.SequenceEqual("Lcom/amplitude/api/AmplitudeClient;"u8) ||
            name.SequenceEqual("Lcom/mixpanel/android/mpmetrics/MixpanelAPI;"u8) ||
            name.SequenceEqual("Lcom/my/tracker/MyTracker;"u8) ||
            name.SequenceEqual("Lcom/adjust/sdk/Adjust;"u8);

        private MethodName ResolveMethod(uint index)
        {
            if (index >= _methodCount) throw new InvalidDataException();
            if (_methods.TryGetValue(index, out var method)) return method;
            var offset = checked((int)(_methodOffset + index * 8));
            var ownerIndex = U16(offset);
            var nameIndex = U32(offset + 4);
            if (ownerIndex >= _typeCount) throw new InvalidDataException();
            var descriptor = U32(checked((int)(_typeOffset + ownerIndex * 4)));
            method = new MethodName(String(descriptor), String(nameIndex));
            _methods.Add(index, method);
            return method;
        }

        private string String(uint index)
        {
            if (index >= _stringCount) throw new InvalidDataException();
            if (_strings.TryGetValue(index, out var text)) return text;
            if (_strings.Count >= 131_072 || _remainingStringCharacters <= 0)
            {
                _signals |= DexSignals.Partial | DexSignals.IncompleteDex;
                return string.Empty;
            }
            var ascii = Ascii(index);
            if (ascii.Length > _remainingStringCharacters)
            {
                _remainingStringCharacters = 0;
                _signals |= DexSignals.Partial | DexSignals.IncompleteDex;
                return string.Empty;
            }
            _remainingStringCharacters -= ascii.Length;
            text = Encoding.ASCII.GetString(ascii);
            _strings[index] = text;
            return text;
        }

        private ReadOnlySpan<byte> Ascii(uint index)
        {
            if (index >= _stringCount) throw new InvalidDataException();
            var offset = checked((int)U32(checked((int)(_stringOffset + index * 4))));
            var length = Uleb(ref offset);
            // All tracked API names, package identifiers and schemes are short ASCII strings.
            if (length > 1024) return default;
            var begin = offset;
            while (offset < validLength && offset - begin <= 1024 && bytes[offset] != 0)
            {
                if (bytes[offset] >= 128) return default;
                offset++;
            }
            if (offset >= validLength || offset - begin != length) throw new InvalidDataException();
            return bytes.AsSpan(begin, offset - begin);
        }

        private int Width(int start, int pc, int units, ushort word)
        {
            var op = (byte)word;
            if (op == 0 && word != 0)
            {
                if (pc + 2 > units) throw new InvalidDataException();
                var count = Unit(start, pc + 1);
                long width = word switch
                {
                    0x0100 => 4L + count * 2L,
                    0x0200 => 2L + count * 4L,
                    0x0300 when pc + 4 <= units && count is 1 or 2 or 4 or 8 =>
                        4L + ((long)count * (Unit(start, pc + 2) | (uint)Unit(start, pc + 3) << 16) + 1) / 2,
                    _ => throw new InvalidDataException()
                };
                if (width > units - pc) throw new InvalidDataException();
                return (int)width;
            }
            return op switch
            {
                <= 0x01 => 1,
                0x02 => 2, 0x03 => 3,
                0x04 => 1, 0x05 => 2, 0x06 => 3,
                0x07 => 1, 0x08 => 2, 0x09 => 3,
                >= 0x0a and <= 0x12 => 1,
                0x13 => 2, 0x14 => 3, 0x15 => 2, 0x16 => 2, 0x17 => 3, 0x18 => 5, 0x19 => 2,
                0x1a => 2, 0x1b => 3, 0x1c => 2,
                0x1d or 0x1e => 1, 0x1f or 0x20 => 2, 0x21 => 1, 0x22 or 0x23 => 2,
                0x24 or 0x25 or 0x26 => 3, 0x27 or 0x28 => 1, 0x29 => 2,
                >= 0x2a and <= 0x2c => 3, >= 0x2d and <= 0x3d => 2,
                >= 0x44 and <= 0x6d => 2, >= 0x6e and <= 0x72 => 3,
                >= 0x74 and <= 0x78 => 3, >= 0x7b and <= 0x8f => 1,
                >= 0x90 and <= 0xaf => 2, >= 0xb0 and <= 0xcf => 1,
                >= 0xd0 and <= 0xe2 => 2, 0xfa or 0xfb => 4,
                0xfc or 0xfd => 3, 0xfe or 0xff => 2,
                _ => throw new InvalidDataException()
            };
        }

        private static void Set(Dictionary<int, Constant> values, int register, Constant value, int count)
        {
            if (register >= count) throw new InvalidDataException();
            if (values.Count >= 64) values.Clear();
            values[register] = value;
        }

        private void AddTarget(int pc, int delta, int size)
        {
            var target = (long)pc + delta;
            if (target < 0 || target >= size) throw new InvalidDataException();
            MarkTarget((int)target);
        }

        private void MarkTarget(int target) => _targetBits[target >> 2] |= (byte)(1 << ((target & 3) * 2));

        private void ReadHandlerTargets(int start, int units, int tries)
        {
            if (tries > _remainingHandlerEntries) throw new InvalidDataException();
            _remainingHandlerEntries -= tries;
            var triesOffset = checked(start + units * 2 + (units & 1) * 2);
            Ensure(triesOffset, checked(tries * 8));
            for (var i = 0; i < tries; i++)
            {
                if ((i & 1023) == 0) CheckCancellation();
                var entry = triesOffset + i * 8;
                if ((ulong)U32(entry) + U16(entry + 4) > (ulong)units)
                    throw new InvalidDataException();
            }
            var position = checked(triesOffset + tries * 8);
            var count = Uleb(ref position);
            if (count > 4096 || count > _remainingHandlerEntries) throw new InvalidDataException();
            _remainingHandlerEntries -= (int)count;
            var remaining = 4096L;
            for (uint i = 0; i < count; i++)
            {
                var size = Sleb(ref position);
                var pairs = Math.Abs((long)size);
                if (pairs > remaining || pairs > _remainingHandlerEntries) throw new InvalidDataException();
                remaining -= pairs;
                _remainingHandlerEntries -= (int)pairs;
                for (long j = 0; j < pairs; j++)
                {
                    if (Uleb(ref position) >= _typeCount) throw new InvalidDataException();
                    var target = Uleb(ref position);
                    if (target >= units) throw new InvalidDataException();
                    MarkTarget((int)target);
                }
                if (size > 0) continue;
                var catchAll = Uleb(ref position);
                if (catchAll >= units) throw new InvalidDataException();
                MarkTarget((int)catchAll);
            }
        }

        private int Sleb(ref int offset)
        {
            long value = 0;
            for (var shift = 0; shift <= 28; shift += 7)
            {
                Ensure(offset, 1);
                var next = bytes[offset++];
                value |= (long)(next & 0x7f) << shift;
                if ((next & 0x80) != 0) continue;
                if ((next & 0x40) != 0) value |= -1L << (shift + 7);
                if (value is < int.MinValue or > int.MaxValue) throw new InvalidDataException();
                return (int)value;
            }
            throw new InvalidDataException();
        }

        private uint Uleb(ref int offset)
        {
            uint value = 0;
            for (var shift = 0; shift <= 28; shift += 7)
            {
                Ensure(offset, 1);
                var next = bytes[offset++];
                if (shift == 28 && (next & 0xf0) != 0) throw new InvalidDataException();
                value |= (uint)(next & 0x7f) << shift;
                if ((next & 0x80) == 0) return value;
            }
            throw new InvalidDataException();
        }

        private void CheckTable(uint count, uint offset, int width, uint max)
        {
            if (count > max || count > 0 && (offset < HeaderSize || (offset & 3) != 0) ||
                (ulong)offset + (ulong)count * (uint)width > (ulong)validLength)
                throw new InvalidDataException();
        }

        private ushort Unit(int start, int index) => U16(checked(start + index * 2));

        private ushort U16(int offset)
        {
            Ensure(offset, 2);
            return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
        }

        private uint U32(int offset)
        {
            Ensure(offset, 4);
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        }

        private void Ensure(int offset, int length)
        {
            if (offset < 0 || length < 0 || offset > validLength - length)
                throw new InvalidDataException();
        }
    }
}
