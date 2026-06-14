using LiteRtLmSharp;

// Minimal demo: stream a single reply from a .litertlm model.
//   dotnet run --project examples/Chat -- "What is 17 + 26?"
// Model path: $LITERTLM_MODEL, else the first arg that ends in .litertlm, else a default.
// Native dir (litert-lm.dll + companions): $LITERTLM_NATIVE_DIR, the app dir, or <drive>:\litert.

string prompt = args.Length > 0 ? args[^1] : "What is 17 + 26? Reply with just the number.";
string model = Environment.GetEnvironmentVariable("LITERTLM_MODEL")
    ?? Array.Find(args, a => a.EndsWith(".litertlm", StringComparison.OrdinalIgnoreCase))
    ?? @"S:\models\gemma-4-E2B-it.litertlm";

Console.Error.WriteLine($"[LiteRtLmSharp] model: {model}");
Console.Error.WriteLine($"[LiteRtLmSharp] prompt: {prompt}");

using var engine = LiteRtLmEngine.Load(model, backend: "cpu");
using var chat = engine.CreateConversation("You are a helpful assistant.");

await foreach (var token in chat.SendMessageAsync(prompt))
    Console.Write(token);

Console.WriteLine();
