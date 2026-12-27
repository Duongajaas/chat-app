using ChatApp.LoadBalancer.Configuration;
using Microsoft.Extensions.FileProviders;

namespace ChatApp.LoadBalancer;

/// <summary>Phục vụ React build, giữ hành vi của chat-app-web/nginx.conf.</summary>
public static class StaticSite
{
    public static void UseStaticSite(this WebApplication app, LoadBalancerOptions settings)
    {
        if (string.IsNullOrWhiteSpace(settings.StaticRoot)) return;
        var files = new PhysicalFileProvider(Path.GetFullPath(settings.StaticRoot));

        app.Use((context, next) =>
        {
            var path = context.Request.Path;
            // SPA fallback: đường dẫn không phải file thì trả index.html. Asset thiếu phải là 404, nếu
            // không trình duyệt sẽ nhận HTML thay cho JavaScript.
            var isAsset = path.StartsWithSegments("/assets");
            if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                && !isAsset && !files.GetFileInfo(path.Value ?? "/").Exists)
                context.Request.Path = "/index.html";
            return next(context);
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            OnPrepareResponse = file =>
            {
                var headers = file.Context.Response.Headers;
                var path = file.Context.Request.Path;
                if (path.StartsWithSegments("/assets")) headers.CacheControl = "public, max-age=31536000, immutable";
                else if (path == "/index.html") headers.CacheControl = "no-cache, no-store, must-revalidate";
                headers.XContentTypeOptions = "nosniff";
                headers.XFrameOptions = "DENY";
                headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
                if (settings.StaticContentSecurityPolicy.Length > 0) headers.ContentSecurityPolicy = settings.StaticContentSecurityPolicy;
                if (file.Context.Request.IsHttps) headers.StrictTransportSecurity = "max-age=31536000";
            }
        });
    }
}
