using Azmcp.Server.Models;

namespace Azmcp.Server.Hosting;

public sealed record ServerOptions(string Transport, string? Urls, bool ReadOnly)
{
    public static ServerOptions Parse(string[] args)
    {
        var index = args is ["server", "start", ..] ? 2 : 0;
        var transport = "stdio";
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

            if (option is not ("--transport" or "--urls") || ++index >= args.Length)
            {
                throw new ToolInputException("Use --transport stdio|http, --urls <binding>, or --read-only.");
            }

            if (option == "--transport")
            {
                transport = args[index];
            }
            else
            {
                urls = args[index];
            }
        }

        if (transport is not ("stdio" or "http"))
        {
            throw new ToolInputException("--transport must be stdio or http.");
        }

        if (urls is not null)
        {
            if (transport != "http" || !Uri.TryCreate(urls, UriKind.Absolute, out var binding)
                || !string.IsNullOrEmpty(binding.UserInfo)
                || !string.IsNullOrEmpty(binding.Query)
                || !string.IsNullOrEmpty(binding.Fragment)
                || binding.AbsolutePath != "/"
                || (binding.Scheme != Uri.UriSchemeHttps
                    && (binding.Scheme != Uri.UriSchemeHttp || !binding.IsLoopback)))
            {
                throw new ToolInputException(
                    "--urls requires HTTP transport and an HTTPS origin, or an HTTP loopback origin.");
            }
        }

        return new(transport, urls, readOnly);
    }
}
