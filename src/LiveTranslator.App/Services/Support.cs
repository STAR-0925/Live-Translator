using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

using LiveTranslator.Core.Providers;
using LiveTranslator.Core.Settings;

namespace LiveTranslator.App.Services;

/// <summary>Encrypts API keys with Windows DPAPI, readable only by the current Windows account.</summary>
public sealed class DpapiProtector : ISecretProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LiveTranslator.ApiKey.v1");

    public string Protect(string plaintext) =>
        Prefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plaintext), Entropy, DataProtectionScope.CurrentUser));

    public string Unprotect(string value)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
            return value; // hand-edited plain key: accepted, encrypted on next save
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value[Prefix.Length..]), Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>Stands in for a misconfigured profile so the problem is shown where translations appear.</summary>
public sealed class MisconfiguredProvider : ITranslationProvider
{
    private readonly string _problem;

    public MisconfiguredProvider(string name, string problem)
    {
        Name = name;
        _problem = problem;
    }

    public string Name { get; }

    public async IAsyncEnumerable<string> TranslateStreamAsync(TranslationRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        throw new ProviderException($"“{Name}”配置有误：{_problem}");
#pragma warning disable CS0162 // an iterator needs a yield statement
        yield break;
#pragma warning restore CS0162
    }

    public Task WarmUpAsync(int connections = 1, CancellationToken ct = default) => Task.CompletedTask;
    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
}
