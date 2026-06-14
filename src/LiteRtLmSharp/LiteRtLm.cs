using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace LiteRtLmSharp;

// A minimal, idiomatic .NET binding for Google's LiteRT-LM C API (c/engine.h), running the engine
// IN-PROCESS via P/Invoke. Load a .litertlm model, open a conversation, stream the reply.
//
//   using var engine = LiteRtLmEngine.Load(@"C:\models\gemma.litertlm");
//   using var chat   = engine.CreateConversation("You are a helpful assistant.");
//   await foreach (var token in chat.SendMessageAsync("What is 17 + 26?"))
//       Console.Write(token);
//
// LiteRT is a trademark of Google LLC. This is a community binding, not an official Google product.
public sealed class LiteRtLmEngine : IDisposable
{
    private readonly EngineHandle _engine;
    private LiteRtLmEngine(EngineHandle engine) => _engine = engine;

    /// <summary>Load a .litertlm model. backend is "cpu" or "gpu".</summary>
    public static LiteRtLmEngine Load(string modelPath, string backend = "cpu", string? cacheDir = null)
    {
        Native.EnsureResolver();
        if (!File.Exists(modelPath)) throw new FileNotFoundException("model file not found", modelPath);

        var settings = Native.litert_lm_engine_settings_create(modelPath, backend, null, null);
        if (settings.IsInvalid) throw new LiteRtLmException("failed to create engine settings");
        using (settings)
        {
            if (!string.IsNullOrEmpty(cacheDir))
                Native.litert_lm_engine_settings_set_cache_dir(settings, cacheDir);

            var engine = Native.litert_lm_engine_create(settings);
            if (engine.IsInvalid) throw new LiteRtLmException($"failed to create engine on backend '{backend}'");
            return new LiteRtLmEngine(engine);
        }
    }

    public LiteRtLmConversation CreateConversation(string? systemPrompt = null)
    {
        var sessionConfig = Native.litert_lm_session_config_create();
        if (sessionConfig.IsInvalid) throw new LiteRtLmException("failed to create session config");
        using (sessionConfig)
        {
            var convConfig = Native.litert_lm_conversation_config_create();
            if (convConfig.IsInvalid) throw new LiteRtLmException("failed to create conversation config");
            using (convConfig)
            {
                Native.litert_lm_conversation_config_set_session_config(convConfig, sessionConfig);
                if (!string.IsNullOrEmpty(systemPrompt))
                    Native.litert_lm_conversation_config_set_system_message(convConfig, systemPrompt);

                var conv = Native.litert_lm_conversation_create(_engine, convConfig);
                if (conv.IsInvalid) throw new LiteRtLmException("failed to create conversation");
                return new LiteRtLmConversation(conv);
            }
        }
    }

    public void Dispose() => _engine.Dispose();
}

public sealed class LiteRtLmConversation : IDisposable
{
    private readonly ConversationHandle _conv;
    private readonly SemaphoreSlim _turn = new(1, 1);
    internal LiteRtLmConversation(ConversationHandle conv) => _conv = conv;

    /// <summary>Send a user message and stream the reply token-by-token.</summary>
    public async IAsyncEnumerable<string> SendMessageAsync(string message, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var state = new StreamState(channel.Writer);
        var gc = GCHandle.Alloc(state);
        using var reg = ct.Register(() => { try { Native.litert_lm_conversation_cancel_process(_conv); } catch { } });
        try
        {
            string msgJson = JsonSerializer.Serialize(new { role = "user", content = message });
            int rc;
            unsafe { rc = Native.litert_lm_conversation_send_message_stream(_conv, msgJson, "{}", IntPtr.Zero, &OnToken, GCHandle.ToIntPtr(gc)); }
            if (rc != 0) channel.Writer.TryComplete(new LiteRtLmException($"send_message_stream returned {rc}"));

            await foreach (var token in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return token;
        }
        finally
        {
            if (gc.IsAllocated) gc.Free();
            _turn.Release();
        }
    }

    // The native engine invokes this on a background thread. It must never throw across the boundary, so
    // the managed sink is passed via the callback_data pointer (a pinned GCHandle).
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe void OnToken(IntPtr callbackData, byte* chunkPtr, byte isFinal, byte* errorPtr)
    {
        try
        {
            if (callbackData == IntPtr.Zero) return;
            if (GCHandle.FromIntPtr(callbackData).Target is not StreamState s) return;

            string? error = errorPtr != null ? Marshal.PtrToStringUTF8((IntPtr)errorPtr) : null;
            if (!string.IsNullOrEmpty(error)) { s.Writer.TryComplete(new LiteRtLmException(error)); return; }

            if (chunkPtr != null)
            {
                string chunk = Marshal.PtrToStringUTF8((IntPtr)chunkPtr) ?? "";
                string delta = s.NextDelta(StreamState.CleanText(chunk));
                if (delta.Length > 0) s.Writer.TryWrite(delta);
            }
            if (isFinal != 0) s.Writer.TryComplete();
        }
        catch { /* swallow — never let a managed exception cross the native boundary */ }
    }

    private sealed class StreamState
    {
        public readonly ChannelWriter<string> Writer;
        private string _emitted = "";
        public StreamState(ChannelWriter<string> w) => Writer = w;

        // The engine may deliver cumulative buffers OR incremental deltas; return only the new suffix either way.
        public string NextDelta(string chunk)
        {
            if (chunk.StartsWith(_emitted, StringComparison.Ordinal)) { var d = chunk.Substring(_emitted.Length); _emitted = chunk; return d; }
            _emitted += chunk; return chunk;
        }

        // The engine streams each token wrapped in a JSON message envelope, e.g.
        // {"role":"assistant","content":[{"type":"text","text":"4"}]} — extract the text.
        public static string CleanText(string raw)
        {
            var trimmed = raw.TrimStart();
            if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[')) return raw;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
                    if (content.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (var part in content.EnumerateArray())
                            if (part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                                sb.Append(txt.GetString());
                        return sb.ToString();
                    }
                }
            }
            catch { /* not an envelope — emit raw */ }
            return raw;
        }
    }

    public void Dispose() => _conv.Dispose();
}

public sealed class LiteRtLmException : Exception
{
    public LiteRtLmException(string message) : base(message) { }
}

// ---- Opaque handles (paired _create/_delete in the C API) ----

internal sealed class EngineSettingsHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public EngineSettingsHandle() : base(true) { }
    protected override bool ReleaseHandle() { Native.litert_lm_engine_settings_delete(handle); return true; }
}
internal sealed class EngineHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public EngineHandle() : base(true) { }
    protected override bool ReleaseHandle() { Native.litert_lm_engine_delete(handle); return true; }
}
internal sealed class SessionConfigHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SessionConfigHandle() : base(true) { }
    protected override bool ReleaseHandle() { Native.litert_lm_session_config_delete(handle); return true; }
}
internal sealed class ConversationConfigHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public ConversationConfigHandle() : base(true) { }
    protected override bool ReleaseHandle() { Native.litert_lm_conversation_config_delete(handle); return true; }
}
internal sealed class ConversationHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public ConversationHandle() : base(true) { }
    protected override bool ReleaseHandle() { Native.litert_lm_conversation_delete(handle); return true; }
}

// ---- P/Invoke surface (verified against LiteRT-LM c/engine.h) ----

internal static unsafe partial class Native
{
    private const string Dll = "litert-lm";
    private static int _resolverSet;

    // The facade litert-lm.dll LoadLibrary's its own companions (dxil/dxcompiler/LiteRtDispatch), which the
    // default loader won't find in a single-file extraction dir — so we locate the native dir and pre-load them.
    public static void EnsureResolver()
    {
        if (Interlocked.Exchange(ref _resolverSet, 1) == 0)
            NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!libraryName.Equals("litert-lm", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
        foreach (var dir in NativeDirs())
        {
            string facade = Path.Combine(dir, "litert-lm.dll");
            if (!File.Exists(facade)) continue;
            foreach (var companion in new[] { "dxil.dll", "dxcompiler.dll", Path.Combine("vendors", "intel_openvino", "dispatch", "LiteRtDispatch.dll") })
            {
                string p = Path.Combine(dir, companion);
                if (File.Exists(p)) { try { NativeLibrary.Load(p); } catch { /* best effort */ } }
            }
            if (NativeLibrary.TryLoad(facade, out IntPtr h)) return h;
        }
        return IntPtr.Zero;
    }

    // Search order for litert-lm.dll + companions: $LITERTLM_NATIVE_DIR, the app dir, then <drive>:\litert.
    private static IEnumerable<string> NativeDirs()
    {
        string? env = Environment.GetEnvironmentVariable("LITERTLM_NATIVE_DIR");
        if (!string.IsNullOrEmpty(env)) yield return env;
        string appDir = AppContext.BaseDirectory;
        yield return appDir;
        string? drive = Path.GetPathRoot(appDir);
        if (!string.IsNullOrEmpty(drive)) yield return Path.Combine(drive, "litert");
    }

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial EngineSettingsHandle litert_lm_engine_settings_create(string modelPath, string backend, string? visionBackend, string? audioBackend);

    [LibraryImport(Dll)]
    public static partial void litert_lm_engine_settings_delete(IntPtr settings);

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void litert_lm_engine_settings_set_cache_dir(EngineSettingsHandle settings, string cacheDir);

    [LibraryImport(Dll)]
    public static partial EngineHandle litert_lm_engine_create(EngineSettingsHandle settings);

    [LibraryImport(Dll)]
    public static partial void litert_lm_engine_delete(IntPtr engine);

    [LibraryImport(Dll)]
    public static partial SessionConfigHandle litert_lm_session_config_create();

    [LibraryImport(Dll)]
    public static partial void litert_lm_session_config_delete(IntPtr sessionConfig);

    [LibraryImport(Dll)]
    public static partial ConversationConfigHandle litert_lm_conversation_config_create();

    [LibraryImport(Dll)]
    public static partial void litert_lm_conversation_config_delete(IntPtr convConfig);

    [LibraryImport(Dll)]
    public static partial void litert_lm_conversation_config_set_session_config(ConversationConfigHandle convConfig, SessionConfigHandle sessionConfig);

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void litert_lm_conversation_config_set_system_message(ConversationConfigHandle convConfig, string systemMessage);

    [LibraryImport(Dll)]
    public static partial ConversationHandle litert_lm_conversation_create(EngineHandle engine, ConversationConfigHandle convConfig);

    [LibraryImport(Dll)]
    public static partial void litert_lm_conversation_delete(IntPtr conversation);

    [LibraryImport(Dll)]
    public static partial void litert_lm_conversation_cancel_process(ConversationHandle conversation);

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int litert_lm_conversation_send_message_stream(
        ConversationHandle conversation,
        string messageJson,
        string contextJson,
        IntPtr visualTokenBudget,
        delegate* unmanaged[Cdecl]<IntPtr, byte*, byte, byte*, void> callback,
        IntPtr callbackData);
}
