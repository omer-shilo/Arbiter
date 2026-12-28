namespace Arbiter.Backends;

public class BackendException : Exception
{
    public string BackendName { get; }
    public int StatusCode { get; }
    public string BodyPreview { get; }

    public BackendException(string backendName, int statusCode, string bodyPreview)
        : base($"Backend '{backendName}' failed with HTTP {statusCode}: {bodyPreview}")
    {
        BackendName = backendName;
        StatusCode = statusCode;
        BodyPreview = bodyPreview;
    }

    public BackendException(string backendName, int statusCode, string bodyPreview, Exception innerException)
        : base($"Backend '{backendName}' failed with HTTP {statusCode}: {bodyPreview}", innerException)
    {
        BackendName = backendName;
        StatusCode = statusCode;
        BodyPreview = bodyPreview;
    }
}

public class BackendNotConfiguredException : Exception
{
    public string BackendName { get; }

    public BackendNotConfiguredException(string backendName, string? message = null)
        : base(message ?? $"Backend '{backendName}' is not configured.")
    {
        BackendName = backendName;
    }
}
