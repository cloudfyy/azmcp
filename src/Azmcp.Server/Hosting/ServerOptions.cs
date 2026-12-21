using Azmcp.Server.Models;

namespace Azmcp.Server.Hosting;

public sealed record ServerOptions(string? Urls, bool ReadOnly)
{
    public static ServerOptions Parse(string[] args)
    {
        var index = args is ["server", "start", ..] ? 2 : 0;
        string? urls = null;
        var readOnly = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (; index < args.Length; index++)
        {
            var option = args[index];
            if (!seen.Add(option))
            {
                throw new ToolInputException("Specify each startup option at most once.");
            }

            if (option == "--read-only")
            {
                readOnly = true;
                continue;
            }

            if (option != "--urls" || ++index >= args.Length)
            {
                throw new ToolInputException("Use --urls <binding> or --read-only.");
            }

            urls = args[index];
        }

        if (urls is not null)
        {
            if (!Uri.TryCreate(urls, UriKind.Absolute, out var binding)
                || !string.IsNullOrEmpty(binding.UserInfo)
                || !string.IsNullOrEmpty(binding.Query)
                || !string.IsNullOrEmpty(binding.Fragment)
                || binding.AbsolutePath != "/"
                || (binding.Scheme != Uri.UriSchemeHttps
                    && (binding.Scheme != Uri.UriSchemeHttp || !binding.IsLoopback)))
            {
                throw new ToolInputException(
                    "--urls requires an HTTPS origin, or an HTTP loopback origin.");
            }
        }

        return new(urls, readOnly);
    }
}
