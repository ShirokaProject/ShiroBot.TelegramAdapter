using ShiroBot.TgMtProto;
using WTelegram;

if (args.Length is < 1 or > 2 || args[0] == "--help" || Console.IsInputRedirected)
{
    Console.Error.WriteLine("Usage: TgUserLogin <new-session-file> [proxy-url] (interactive terminal required)");
    return args is ["--help"] ? 0 : 1;
}

var sessionPath = Path.GetFullPath(args[0]);
if (File.Exists(sessionPath))
{
    Console.Error.WriteLine("Choose a new session filename. The existing file was left intact.");
    return 1;
}
var apiId = Read("API ID");
if (!int.TryParse(apiId, out var id) || id <= 0)
{
    Console.Error.WriteLine("API ID must be a positive integer.");
    return 1;
}
var apiHash = Read("API Hash", secret: true);
var phone = Read("Phone number with country code", secret: true);
var created = false;
try
{
    Directory.CreateDirectory(Path.GetDirectoryName(sessionPath)!);
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    using (File.Open(sessionPath, options)) created = true;

    Helpers.Log = (_, _) => { };
    await using (var client = new Client(key => key switch
    {
        "api_id" => apiId,
        "api_hash" => apiHash,
        "session_pathname" => sessionPath,
        "device_model" => "ShiroBot",
        _ => null
    }))
    {
        MtprotoSession.ConfigureProxy(client, args.ElementAtOrDefault(1));
        var next = await client.Login(phone);
        while (next is not null)
        {
            var value = next switch
            {
                "verification_code" => Read("Telegram verification code", secret: true),
                "password" => Read("Telegram two-step verification password", secret: true),
                "email" => Read("Verification email"),
                "email_verification_code" => Read("Email verification code", secret: true),
                "name" => throw new InvalidOperationException("An existing Telegram account is required."),
                _ => throw new InvalidOperationException("Telegram requested an unsupported authorization step.")
            };
            next = await client.Login(value);
        }
        if (client.User is not { IsBot: false } user)
            throw new InvalidOperationException("Telegram did not authorize a personal account.");
        Console.WriteLine($"Telegram user ID: {user.id}");
    }
    Console.WriteLine($"Session file: {sessionPath}");
    return 0;
}
catch (Exception error)
{
    if (created) File.Delete(sessionPath);
    Console.Error.WriteLine(error is TL.RpcException rpc
        ? $"Telegram rejected authorization (RPC {rpc.Code})."
        : $"Authorization failed ({error.GetType().Name}).");
    return 1;
}

static string Read(string prompt, bool secret = false)
{
    Console.Write(prompt + ": ");
    if (!secret) return Console.ReadLine()?.Trim() ?? string.Empty;
    var value = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
        else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
    }
    Console.WriteLine();
    return value.ToString();
}
