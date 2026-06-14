# LiteRtLmSharp

A minimal, idiomatic **.NET binding for Google's [LiteRT-LM](https://github.com/google-ai-edge/LiteRT-LM) C API** — run on-device LLMs (Gemma, etc.) **in-process** from C# via P/Invoke. No subprocess, no JNI, no Bazel needed at consume time.

```csharp
using LiteRtLmSharp;

using var engine = LiteRtLmEngine.Load(@"C:\models\gemma-4-E2B-it.litertlm", backend: "cpu");
using var chat   = engine.CreateConversation("You are a helpful assistant.");

await foreach (var token in chat.SendMessageAsync("What is 17 + 26?"))
    Console.Write(token);
// => 43
```

Verified end-to-end on Windows x64 with **Gemma 4 E2B** on the CPU backend (.NET 8 and .NET 11 CoreCLR).

## Receipts

Run against the real `gemma-4-E2B-it.litertlm` (2.4 GB) on CPU:

```
$ dotnet run --project examples/Chat -- "What is 17 + 26? Reply with just the number."
43
```

The engine's own loader log (stderr) confirms it memory-mapped the genuine model and ran on the CPU accelerator — not a stubbed response:

```
litert_lm_loader.cc:220] mmap_status is ok
model_resources_litert_lm.cc] model_type: TF_LITE_EMBEDDER  litert model size: 103811720
engine_settings.cc] MainExecutorSettings: backend: CPU ... model_path: ...\gemma-4-E2B-it.litertlm
cpu_registry.cc:42] CPU accelerator registered.
43
```

Load-to-answer was ~1.4 s. Arbitrary arithmetic (17 + 26 = 43) is the receipt that this is real inference, not a canned string — and the same `.litertlm` artifact runs unchanged on LiteRT-LM's Android target.

## How it works

A LiteRT-LM single-file build exposes a flat C API (`c/engine.h`): opaque handles created/destroyed in pairs, and `litert_lm_conversation_send_message_stream` which fires a token callback. This binding maps that API with source-generated `[LibraryImport]`, wraps each opaque handle in a `SafeHandle`, and bridges the native streaming callback (a pinned, never-throwing `[UnmanagedCallersOnly]` function pointer) into an `IAsyncEnumerable<string>`.

## Native runtime

This package does **not** redistribute LiteRT-LM's native binaries or any model weights — fetch them yourself. You need `litert-lm.dll` and its companions (`dxil.dll`, `dxcompiler.dll`, `LiteRtDispatch.dll`) reachable at runtime. The resolver looks, in order:

1. `LITERTLM_NATIVE_DIR` (environment variable)
2. the application's base directory
3. `<drive>:\litert`

Models are `.litertlm` files (the same artifact LiteRT-LM uses on Android).

## Backends

`"cpu"` works everywhere. `"gpu"` uses LiteRT's WebGPU accelerator where available.

## Status

`0.1.0` — text generation on CPU. Vision/audio and the GPU path are not yet surfaced.

## License & trademark

MIT (this binding). **LiteRT is a trademark of Google LLC. This is an independent community binding, not an official Google product**, and is not affiliated with or endorsed by Google. LiteRT-LM itself is licensed by Google under Apache-2.0; Gemma and other models carry their own licenses — review them before use.
