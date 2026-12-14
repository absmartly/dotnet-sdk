namespace ABSmartly.Sdk.Tests;

public static class H
{
    // The codings an Accept-Encoding value accepts, lowercased: listed with a quality above 0 (none
    // means 1).
    public static List<string> AcceptableCodings(string acceptEncoding) =>
        acceptEncoding.Split(',')
            .Select(c => System.Net.Http.Headers.StringWithQualityHeaderValue.Parse(c.Trim()))
            .Where(c => (c.Quality ?? 1) > 0)
            .Select(c => c.Value.ToLowerInvariant())
            .ToList();

    public static ABSmartlyServiceConfiguration ServiceConfig(string application, string endpoint, string environment,
        string apiKey)
    {
        return new()
        {
            Application = application,
            Endpoint = endpoint,
            Environment = environment,
            ApiKey = apiKey
        };
    }
}