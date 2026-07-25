using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace AstronomyCloud.ConnectorCore;

public sealed class CloudConnectorClient : IAsyncDisposable
{
    private static readonly TimeSpan CredentialRefreshWindow = TimeSpan.FromMinutes(5);
    private readonly ConnectorClientOptions options;
    private readonly HttpClient httpClient;
    private readonly HttpClient uploadHttpClient;
    private readonly ISecureCredentialStore credentialStore;
    private readonly SemaphoreSlim credentialGate = new(1, 1);
    private ConnectorCredentials? credentials;
    private bool credentialsLoaded;

    public CloudConnectorClient(ConnectorClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.BaseUri.IsAbsoluteUri)
        {
            throw new ArgumentException("The Astronomy Cloud base URI must be absolute.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.DeviceName))
        {
            throw new ArgumentException("A device name is required.", nameof(options));
        }

        this.options = options;
        credentialStore = options.CredentialStore ?? new PlatformSecureCredentialStore();
        if (options.HttpMessageHandler is null)
        {
            httpClient = new HttpClient();
            uploadHttpClient = new HttpClient();
        }
        else
        {
            httpClient = new HttpClient(options.HttpMessageHandler, disposeHandler: false);
            uploadHttpClient =
                new HttpClient(options.HttpMessageHandler, disposeHandler: false);
        }

        httpClient.Timeout = options.RequestTimeout;
        uploadHttpClient.Timeout = Timeout.InfiniteTimeSpan;
        httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"AstronomyCloudConnector/{SafeProductVersion(options.ClientVersion)}");
    }

    public ConnectorClientOptions Options => options;

    public async Task<DeviceAuthorizationFlow> BeginDeviceAuthorizationAsync(
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            connectionType = options.ConnectionType.ToWireValue(),
            name = options.DeviceName.Trim(),
            platform = NullIfWhiteSpace(options.Platform),
            clientVersion = NullIfWhiteSpace(options.ClientVersion),
        };
        using var document = await SendJsonDocumentAsync(
            HttpMethod.Post,
            ConnectorApiRoutes.DeviceAuthorizations,
            payload,
            authenticated: false,
            cancellationToken).ConfigureAwait(false);
        var root = TryGetProperty(
            document.RootElement,
            "deviceAuthorization",
            out var deviceAuthorization)
            ? deviceAuthorization
            : Unwrap(document.RootElement, "authorization");
        var authorization = root.Deserialize<DeviceAuthorization>(ConnectorJson.Options)
            ?? throw new InvalidDataException("The device authorization response is empty.");
        if (string.IsNullOrWhiteSpace(authorization.DeviceCode)
            || string.IsNullOrWhiteSpace(authorization.UserCode)
            || string.IsNullOrWhiteSpace(authorization.VerificationUri))
        {
            throw new InvalidDataException("The device authorization response is incomplete.");
        }

        return new DeviceAuthorizationFlow(
            authorization,
            authorization.ExpiresAt);
    }

    public async Task<ConnectorCredentials> PollDeviceAuthorizationAsync(
        DeviceAuthorizationFlow flow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        if (flow.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            throw new CloudApiException(
                HttpStatusCode.BadRequest,
                "DEVICE_CODE_EXPIRED",
                "The device authorization has expired.");
        }

        var token = await SendTokenRequestAsync(
            new
            {
                grantType = "urn:ietf:params:oauth:grant-type:device_code",
                deviceCode = flow.Authorization.DeviceCode,
            },
            cancellationToken).ConfigureAwait(false);
        var resolved = token.ToCredentials(DateTimeOffset.UtcNow);
        await SaveCredentialsAsync(resolved, cancellationToken).ConfigureAwait(false);
        return resolved;
    }

    public async Task<ConnectorCredentials> CompleteDeviceAuthorizationAsync(
        DeviceAuthorizationFlow flow,
        CancellationToken cancellationToken = default)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, flow.Authorization.IntervalSeconds));
        while (DateTimeOffset.UtcNow < flow.ExpiresAt)
        {
            try
            {
                return await PollDeviceAuthorizationAsync(flow, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (CloudApiException exception)
                when (exception.Code?.ToUpperInvariant() is "AUTHORIZATION_PENDING" or "SLOW_DOWN")
            {
                if (exception.Code?.Equals("SLOW_DOWN", StringComparison.OrdinalIgnoreCase) == true)
                {
                    interval += TimeSpan.FromSeconds(5);
                }

                await Task.Delay(exception.RetryAfter ?? interval, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        throw new CloudApiException(
            HttpStatusCode.BadRequest,
            "DEVICE_CODE_EXPIRED",
            "The device authorization has expired.");
    }

    public async Task<bool> HasCredentialsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureCredentialsLoadedAsync(cancellationToken).ConfigureAwait(false);
        return credentials is not null;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            credentials = null;
            credentialsLoaded = true;
            await credentialStore.DeleteAsync(options.CredentialKey, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            credentialGate.Release();
        }
    }

    public async Task<IReadOnlyList<CloudProjectSummary>> ListProjectsAsync(
        CancellationToken cancellationToken = default)
    {
        var result = await SendJsonAsync<ProjectsResponse>(
            HttpMethod.Get,
            ConnectorApiRoutes.Projects,
            payload: null,
            authenticated: true,
            cancellationToken).ConfigureAwait(false);
        return result.Projects;
    }

    public async Task<ImportCapabilities> GetImportCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        using var document = await SendJsonDocumentAsync(
            HttpMethod.Get,
            ConnectorApiRoutes.Capabilities,
            payload: null,
            authenticated: false,
            cancellationToken).ConfigureAwait(false);
        var root = Unwrap(document.RootElement, "capabilities");
        var imports = TryGetProperty(root, "upload", out var value)
            ? value
            : TryGetProperty(root, "imports", out value)
                ? value
                : root;
        var extensions = ReadStringArray(
            imports,
            "supportedExtensions",
            "supportedUploadExtensions",
            "extensions");
        var maximumFileBytes = ReadInt64(
            imports,
            "maximumFileBytes",
            "maxFileBytes",
            "maximumUploadBytes");
        if (extensions.Count == 0)
        {
            throw new InvalidDataException(
                "Astronomy Cloud did not return any supported import extensions.");
        }

        return new ImportCapabilities(
            new HashSet<string>(
                extensions.Select(extension => extension.TrimStart('.')),
                StringComparer.OrdinalIgnoreCase),
            maximumFileBytes);
    }

    public Task<ImportPreparation> PrepareImportAsync(
        PrepareImportRequest request,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<PrepareImportResponse>(
                HttpMethod.Post,
                ConnectorApiRoutes.ImportsPrepare,
                request,
                authenticated: true,
                cancellationToken)
            .ContinueWith(
                task => task.GetAwaiter().GetResult().Preparation,
                cancellationToken,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

    public async Task HeartbeatAsync(
        ConnectorHeartbeat heartbeat,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post,
            ConnectorApiRoutes.Heartbeat,
            heartbeat,
            authenticated: true,
            upload: null,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<MultipartState> GetMultipartStateAsync(
        PreparedUpload upload,
        CancellationToken cancellationToken = default)
    {
        var response = await SendUploadJsonAsync<MultipartStateResponse>(
            HttpMethod.Get,
            ConnectorApiRoutes.MultipartState(upload.TusUrl),
            upload,
            payload: null,
            cancellationToken).ConfigureAwait(false);
        return response.State;
    }

    public Task<Uri> CreateMultipartPartUrlAsync(
        PreparedUpload upload,
        int partNumber,
        long byteSize,
        CancellationToken cancellationToken = default) =>
        SendUploadJsonAsync<UploadPartUrlResponse>(
                HttpMethod.Post,
                ConnectorApiRoutes.MultipartPart(upload.TusUrl, partNumber),
                upload,
                new { byteSize },
                cancellationToken)
            .ContinueWith(
                task => new Uri(task.GetAwaiter().GetResult().Url, UriKind.Absolute),
                cancellationToken,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

    public async Task CompleteMultipartAsync(
        PreparedUpload upload,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendUploadAsync(
            HttpMethod.Post,
            ConnectorApiRoutes.MultipartComplete(upload.TusUrl),
            upload,
            payload: null,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<UploadFinalization> FinalizeUploadAsync(
        PreparedUpload upload,
        string checksumSha256,
        CancellationToken cancellationToken = default) =>
        SendUploadJsonAsync<UploadFinalization>(
            HttpMethod.Post,
            ConnectorApiRoutes.FinalizeUpload(upload.TusUrl),
            upload,
            new { checksumSha256 },
            cancellationToken);

    internal HttpClient UploadHttpClient => uploadHttpClient;

    public ValueTask DisposeAsync()
    {
        uploadHttpClient.Dispose();
        httpClient.Dispose();
        credentialGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<ConnectorTokenResponse> SendTokenRequestAsync(
        object payload,
        CancellationToken cancellationToken)
    {
        using var document = await SendJsonDocumentAsync(
            HttpMethod.Post,
            ConnectorApiRoutes.Token,
            payload,
            authenticated: false,
            cancellationToken).ConfigureAwait(false);
        var root = Unwrap(document.RootElement, "token");
        return root.Deserialize<ConnectorTokenResponse>(ConnectorJson.Options)
            ?? throw new InvalidDataException("The connector token response is empty.");
    }

    private async Task<T> SendJsonAsync<T>(
        HttpMethod method,
        string route,
        object? payload,
        bool authenticated,
        CancellationToken cancellationToken)
    {
        using var document = await SendJsonDocumentAsync(
            method,
            route,
            payload,
            authenticated,
            cancellationToken).ConfigureAwait(false);
        return document.RootElement.Deserialize<T>(ConnectorJson.Options)
            ?? throw new InvalidDataException("The Astronomy Cloud response is empty.");
    }

    private async Task<JsonDocument> SendJsonDocumentAsync(
        HttpMethod method,
        string route,
        object? payload,
        bool authenticated,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            method,
            route,
            payload,
            authenticated,
            upload: null,
            cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        if (response.Content.Headers.ContentLength == 0)
        {
            return JsonDocument.Parse("{}");
        }

        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string route,
        object? payload,
        bool authenticated,
        PreparedUpload? upload,
        CancellationToken cancellationToken)
    {
        var body = payload is null
            ? null
            : JsonSerializer.Serialize(payload, ConnectorJson.Options);
        for (var authorizationAttempt = 0; authorizationAttempt < 2; authorizationAttempt++)
        {
            var accessToken = authenticated
                ? await GetAccessTokenAsync(
                    forceRefresh: authorizationAttempt > 0,
                    cancellationToken).ConfigureAwait(false)
                : null;
            var response = await RetryPolicy.SendAsync(
                httpClient,
                () => CreateRequest(method, route, body, accessToken, upload),
                options.MaximumRequestAttempts,
                cancellationToken).ConfigureAwait(false);
            if (authenticated
                && response.StatusCode == HttpStatusCode.Unauthorized
                && authorizationAttempt == 0)
            {
                response.Dispose();
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var exception = await CreateApiExceptionAsync(response, cancellationToken)
                    .ConfigureAwait(false);
                response.Dispose();
                throw exception;
            }

            return response;
        }

        throw new InvalidOperationException("Connector authentication could not be refreshed.");
    }

    private Task<HttpResponseMessage> SendUploadAsync(
        HttpMethod method,
        string route,
        PreparedUpload upload,
        object? payload,
        CancellationToken cancellationToken) =>
        SendAsync(
            method,
            route,
            payload,
            authenticated: false,
            upload,
            cancellationToken);

    private async Task<T> SendUploadJsonAsync<T>(
        HttpMethod method,
        string route,
        PreparedUpload upload,
        object? payload,
        CancellationToken cancellationToken)
    {
        using var response = await SendUploadAsync(
            method,
            route,
            upload,
            payload,
            cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(
                stream,
                ConnectorJson.Options,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("The upload response is empty.");
    }

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string route,
        string? body,
        string? accessToken,
        PreparedUpload? upload)
    {
        var request = new HttpRequestMessage(method, ResolveUri(route));
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (upload is not null)
        {
            foreach (var header in upload.Headers)
            {
                if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                else if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                {
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            if (!request.Headers.Contains("Authorization"))
            {
                request.Headers.TryAddWithoutValidation(
                    "Authorization",
                    $"CloudUpload {upload.UploadToken}");
            }
        }

        return request;
    }

    private async Task<string> GetAccessTokenAsync(
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        await credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadCredentialsUnderLockAsync(cancellationToken).ConfigureAwait(false);
            if (credentials is null)
            {
                throw new InvalidOperationException(
                    "This connector is not paired with Astronomy Cloud.");
            }

            if (!forceRefresh
                && credentials.ExpiresAt > DateTimeOffset.UtcNow.Add(CredentialRefreshWindow))
            {
                return credentials.AccessToken;
            }

            var response = await SendTokenRequestAsync(
                new
                {
                    grantType = "refresh_token",
                    refreshToken = credentials.RefreshToken,
                },
                cancellationToken).ConfigureAwait(false);
            credentials = response.ToCredentials(DateTimeOffset.UtcNow);
            await PersistCredentialsUnderLockAsync(credentials, cancellationToken)
                .ConfigureAwait(false);
            return credentials.AccessToken;
        }
        finally
        {
            credentialGate.Release();
        }
    }

    private async Task EnsureCredentialsLoadedAsync(CancellationToken cancellationToken)
    {
        await credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadCredentialsUnderLockAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            credentialGate.Release();
        }
    }

    private async Task LoadCredentialsUnderLockAsync(CancellationToken cancellationToken)
    {
        if (credentialsLoaded)
        {
            return;
        }

        var value = await credentialStore.ReadAsync(options.CredentialKey, cancellationToken)
            .ConfigureAwait(false);
        credentials = value is null
            ? null
            : JsonSerializer.Deserialize<ConnectorCredentials>(value, ConnectorJson.Options);
        credentialsLoaded = true;
    }

    private async Task SaveCredentialsAsync(
        ConnectorCredentials value,
        CancellationToken cancellationToken)
    {
        await credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            credentials = value;
            credentialsLoaded = true;
            await PersistCredentialsUnderLockAsync(value, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            credentialGate.Release();
        }
    }

    private Task PersistCredentialsUnderLockAsync(
        ConnectorCredentials value,
        CancellationToken cancellationToken) =>
        credentialStore.WriteAsync(
            options.CredentialKey,
            JsonSerializer.Serialize(value, ConnectorJson.Options),
            cancellationToken);

    private Uri ResolveUri(string route)
    {
        if (Uri.TryCreate(route, UriKind.Absolute, out var absolute)
            && (absolute.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || absolute.Scheme.Equals(
                    Uri.UriSchemeHttps,
                    StringComparison.OrdinalIgnoreCase)))
        {
            return absolute;
        }

        var baseValue = options.BaseUri.ToString().TrimEnd('/');
        var relative = route.StartsWith('/') ? route : $"/{route}";
        if (options.BaseUri.AbsolutePath.TrimEnd('/')
                .EndsWith(ConnectorApiRoutes.ApiPrefix, StringComparison.OrdinalIgnoreCase)
            && relative.StartsWith(
                $"{ConnectorApiRoutes.ApiPrefix}/",
                StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[ConnectorApiRoutes.ApiPrefix.Length..];
        }

        return new Uri($"{baseValue}{relative}", UriKind.Absolute);
    }

    private static async Task<CloudApiException> CreateApiExceptionAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string? code = null;
        var message = $"Astronomy Cloud returned HTTP {(int)response.StatusCode}.";
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var root = document.RootElement;
            if (TryGetProperty(root, "error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    code = error.GetString();
                }
                else if (error.ValueKind == JsonValueKind.Object)
                {
                    code = StringProperty(error, "code");
                    message = StringProperty(error, "message") ?? message;
                }
            }

            code ??= StringProperty(root, "code");
            message = StringProperty(root, "errorDescription")
                ?? StringProperty(root, "error_description")
                ?? StringProperty(root, "message")
                ?? message;
        }
        catch (JsonException)
        {
        }

        return new CloudApiException(
            response.StatusCode,
            code,
            message,
            RetryPolicy.RetryAfter(response));
    }

    private static JsonElement Unwrap(JsonElement root, string propertyName) =>
        TryGetProperty(root, propertyName, out var value) ? value : root;

    private static bool TryGetProperty(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? StringProperty(JsonElement element, string propertyName) =>
        TryGetProperty(element, propertyName, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string> ReadStringArray(
        JsonElement element,
        params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (!TryGetProperty(element, propertyName, out var value)
                || value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            return value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .OfType<string>()
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .ToArray();
        }

        return [];
    }

    private static long? ReadInt64(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (!TryGetProperty(element, propertyName, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(
                    value.GetString(),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out number))
            {
                return number;
            }
        }

        return null;
    }

    private static string SafeProductVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "dev";
        }

        var safe = string.Concat(value.Where(character =>
            char.IsLetterOrDigit(character) || character is '.' or '-' or '_'));
        return safe.Length == 0 ? "dev" : safe;
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
