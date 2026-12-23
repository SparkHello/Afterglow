using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Afterglow.Limiter;

internal sealed class WfpException(uint code) : Exception
{
    internal uint Code { get; } = code;
}

/// <summary>
/// Dedicated, dynamic BFE session. Each of four ALE layers gets the same two mandatory conditions.
/// Fields track the 64-bit Windows SDK layouts in fwpmtypes.h and fwptypes.h.
/// </summary>
internal sealed unsafe class WfpSession : IDisposable
{
    internal static readonly Guid[] Layers =
    [
        new("c38d57d1-05a7-4c33-904f-7fbceee60e82"), // AUTH_CONNECT_V4
        new("4a72393b-319f-44bc-84c3-ba54dc3bb6b4"), // AUTH_CONNECT_V6
        new("e1cd9fe7-f4b5-4273-96c0-592e482ae802"), // AUTH_RECV_ACCEPT_V4
        new("a3b42c97-9f04-4672-b87e-cee9c4e9c47f")  // AUTH_RECV_ACCEPT_V6
    ];
    internal static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    internal static readonly Guid UserId = new("af043a0a-b34d-4f86-979c-c90371af6e66");
    private const uint Dynamic = 1, AuthWinnt = 10, ByteBlobType = 12, SecurityDescriptorType = 14;
    private const uint Block = 0x1001;

    private nint _engine;
    private WfpSession() { }
    internal bool ClosedCleanly { get; private set; }

    internal static WfpSession Restrict(string image, SecurityIdentifier sid)
    {
        if (!SupportedLayout) throw new PlatformNotSupportedException();
        var session = new WfpSession();
        try
        {
            fixed (char* label = "Afterglow · 临时联网限制")
            {
                var data = new Display { Name = label };
                var settings = new Session { Display = data, Flags = Dynamic, TransactionTimeout = 2500 };
                Check(FwpmEngineOpen0(null, AuthWinnt, 0, ref settings, out session._engine));
                Check(FwpmGetAppIdFromFileName0(image, out nint app));
                try { session.Install(app, sid, data); }
                finally { FwpmFreeMemory0(ref app); }
            }
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    internal static byte[] UserDescriptor(SecurityIdentifier sid)
    {
        // FWP_ACTRL_MATCH_FILTER (0x1) granted only to the authenticated desktop user's SID.
        var sd = new RawSecurityDescriptor("O:SYG:SYD:(A;;0x00000001;;;" + sid.Value + ")");
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private void Install(nint app, SecurityIdentifier sid, Display label)
    {
        if (app == 0 || ((Blob*)app)->Size == 0 || ((Blob*)app)->Data == 0) throw new InvalidDataException();
        var sd = UserDescriptor(sid);
        fixed (byte* bytes = sd)
        {
            var sdBlob = new Blob { Size = (uint)sd.Length, Data = (nint)bytes };
            var conditions = stackalloc Condition[2];
            conditions[0] = new() { Key = AppId, Value = new() { Type = ByteBlobType, Data = app } };
            conditions[1] = new() { Key = UserId, Value = new() { Type = SecurityDescriptorType, Data = (nint)(&sdBlob) } };

            var subLayer = new SubLayer { Key = Guid.NewGuid(), Display = label, Weight = 0x8000 };
            var ids = new ulong[Layers.Length];
            Check(FwpmTransactionBegin0(_engine, 0));
            try
            {
                Check(FwpmSubLayerAdd0(_engine, ref subLayer, 0));
                for (int i = 0; i < Layers.Length; i++)
                {
                    var filter = new Filter
                    {
                        Key = Guid.NewGuid(), Display = label, SubLayer = subLayer.Key, Layer = Layers[i],
                        Count = 2, Conditions = conditions, Action = new() { Type = Block }
                    };
                    Check(FwpmFilterAdd0(_engine, ref filter, 0, out ids[i]));
                }
                Check(FwpmTransactionCommit0(_engine));
            }
            catch { _ = FwpmTransactionAbort0(_engine); throw; }

            // Confirm that all four filters are present. Never fall back to a broader condition.
            for (int i = 0; i < Layers.Length; i++)
            {
                Check(FwpmFilterGetById0(_engine, ids[i], out var result));
                try
                {
                    var f = (Filter*)result;
                    if (f == null || f->Layer != Layers[i] || f->SubLayer != subLayer.Key ||
                        f->Count != 2 || f->Action.Type != Block) throw new InvalidDataException();
                }
                finally { FwpmFreeMemory0(ref result); }
            }
        }
    }

    public void Dispose()
    {
        var engine = Interlocked.Exchange(ref _engine, 0);
        if (engine != 0) ClosedCleanly = FwpmEngineClose0(engine) == 0;
    }

    private static void Check(uint code)
    {
        if (code != 0) throw new WfpException(code);
    }

    // A layout mismatch is fatal. No operation may proceed with incorrect native offsets.
    internal static bool SupportedLayout =>
        IntPtr.Size == 8 && sizeof(Display) == 16 && sizeof(Blob) == 16 &&
        sizeof(Session) == 72 && sizeof(SubLayer) == 72 && sizeof(Condition) == 40 &&
        sizeof(Filter) == 200 && Marshal.OffsetOf<Filter>(nameof(Filter.Conditions)) == 120 &&
        Marshal.OffsetOf<Filter>(nameof(Filter.Action)) == 128;

    [StructLayout(LayoutKind.Sequential)]
    private struct Display { public char* Name, Description; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Session
    {
        public Guid Key;
        public Display Display;
        public uint Flags, TransactionTimeout, Pid;
        public nint Sid, Username;
        public int KernelMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public uint Size; public nint Data; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubLayer
    {
        public Guid Key;
        public Display Display;
        public uint Flags;
        public nint Provider;
        public Blob ProviderData;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeValue { public uint Type; public nint Data; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Condition { public Guid Key; public uint MatchType; public NativeValue Value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeAction { public uint Type; public Guid Key; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Filter
    {
        public Guid Key;
        public Display Display;
        public uint Flags;
        public nint Provider;
        public Blob ProviderData;
        public Guid Layer, SubLayer;
        public NativeValue Weight;
        public uint Count;
        public Condition* Conditions;
        public NativeAction Action;
        public ulong ContextLow, ContextHigh;
        public nint Reserved;
        public ulong Id;
        public NativeValue EffectiveWeight;
    }

    private const string Wfp = "fwpuclnt.dll";
    [DllImport(Wfp, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(string? server, uint auth, nint identity, ref Session session, out nint engine);
    [DllImport(Wfp)] private static extern uint FwpmEngineClose0(nint engine);
    [DllImport(Wfp, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint FwpmGetAppIdFromFileName0(string path, out nint app);
    [DllImport(Wfp)] private static extern void FwpmFreeMemory0(ref nint memory);
    [DllImport(Wfp)] private static extern uint FwpmTransactionBegin0(nint engine, uint flags);
    [DllImport(Wfp)] private static extern uint FwpmTransactionCommit0(nint engine);
    [DllImport(Wfp)] private static extern uint FwpmTransactionAbort0(nint engine);
    [DllImport(Wfp)] private static extern uint FwpmSubLayerAdd0(nint engine, ref SubLayer subLayer, nint descriptor);
    [DllImport(Wfp)] private static extern uint FwpmFilterAdd0(nint engine, ref Filter filter, nint descriptor, out ulong id);
    [DllImport(Wfp)] private static extern uint FwpmFilterGetById0(nint engine, ulong id, out nint result);
}
