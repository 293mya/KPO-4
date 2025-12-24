using Microsoft.AspNetCore.Builder;
using System.Net.Http;
using System.IO;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

builder.Services.AddHttpClient();

var app = builder.Build();

app.UseCors("AllowAll");

var httpClientFactory = app.Services.GetRequiredService<IHttpClientFactory>();

// ===== API GATEWAY - ROUTING =====

// Health Check
app.MapGet("/health", () => Results.Ok(new { status = "Gateway is running" }));

// Payments Service routes
app.MapPost("/payments/{**route}", async (HttpContext context, IHttpClientFactory factory) =>
{
    await ForwardRequest(context, factory, "http://payments:5001", context.Request.Path.ToString());
});

app.MapGet("/payments/{**route}", async (HttpContext context, IHttpClientFactory factory) =>
{
    await ForwardRequest(context, factory, "http://payments:5001", context.Request.Path.ToString());
});

// Orders Service routes
app.MapPost("/orders/{**route}", async (HttpContext context, IHttpClientFactory factory) =>
{
    await ForwardRequest(context, factory, "http://orders:5002", context.Request.Path.ToString());
});

app.MapGet("/orders/{**route}", async (HttpContext context, IHttpClientFactory factory) =>
{
    await ForwardRequest(context, factory, "http://orders:5002", context.Request.Path.ToString());
});

app.Run("http://0.0.0.0:5100");

// ===== HELPER FUNCTION =====

async Task ForwardRequest(HttpContext context, IHttpClientFactory factory, string baseUrl, string path)
{
    try
    {
        var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);

        string targetUrl = $"{baseUrl}{path}";

        // Add query string
        if (!string.IsNullOrEmpty(context.Request.QueryString.Value))
        {
            targetUrl += context.Request.QueryString.Value;
        }

        using var requestMessage = new HttpRequestMessage(
            new HttpMethod(context.Request.Method), targetUrl);

        // Copy headers (exclude problematic ones)
        foreach (var header in context.Request.Headers)
        {
            string headerKey = header.Key;

            // Skip these headers - they will be set automatically or cause issues
            if (headerKey.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                headerKey.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                headerKey.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                headerKey.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                requestMessage.Headers.TryAddWithoutValidation(headerKey, header.Value.ToArray());
            }
            catch
            {
                // Skip problematic headers
            }
        }

        // Copy body for POST/PUT/PATCH/DELETE
        if (context.Request.ContentLength.HasValue && context.Request.ContentLength > 0)
        {
            var memoryStream = new MemoryStream();
            await context.Request.Body.CopyToAsync(memoryStream);
            memoryStream.Seek(0, SeekOrigin.Begin);

            var content = new ByteArrayContent(memoryStream.ToArray());

            if (context.Request.ContentType != null)
            {
                content.Headers.ContentType =
                    new System.Net.Http.Headers.MediaTypeHeaderValue(context.Request.ContentType);
            }

            requestMessage.Content = content;
        }

        // Send request WITHOUT automatic Transfer-Encoding
        var handler = new HttpClientHandler();
        using var response = await client.SendAsync(requestMessage);

        // Set response status
        context.Response.StatusCode = (int)response.StatusCode;

        // Read the response body FIRST as ByteArray
        byte[] responseBody = await response.Content.ReadAsByteArrayAsync();

        // Clear any default headers that might cause issues
        context.Response.Headers.Clear();

        // Copy response headers MANUALLY (exclude Transfer-Encoding and Content-Length)
        foreach (var header in response.Headers)
        {
            if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    context.Response.Headers[header.Key] = header.Value.ToArray();
                }
                catch
                {
                    // Skip problematic headers
                }
            }
        }

        // Copy content headers
        if (response.Content != null)
        {
            foreach (var header in response.Content.Headers)
            {
                if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        context.Response.Headers[header.Key] = header.Value.ToArray();
                    }
                    catch
                    {
                        // Skip problematic headers
                    }
                }
            }
        }

        // Set Content-Length explicitly
        context.Response.Headers["Content-Length"] = responseBody.Length.ToString();

        // Write response body
        await context.Response.Body.WriteAsync(responseBody, 0, responseBody.Length);
    }
    catch (Exception ex)
    {
        context.Response.StatusCode = 502;
        context.Response.ContentType = "application/json";

        var errorResponse = new
        {
            error = "Bad Gateway",
            message = ex.Message
        };

        var jsonResponse = System.Text.Json.JsonSerializer.Serialize(errorResponse);
        await context.Response.WriteAsync(jsonResponse);
    }
}
