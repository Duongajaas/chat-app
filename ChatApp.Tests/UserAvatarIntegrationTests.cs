using System.Security.Claims;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatApp.Common;
using ChatApp.Controllers;
using ChatApp.DTOs;
using ChatApp.Models;
using ChatApp.Options;
using ChatApp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ChatApp.Tests;

public class UserAvatarIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Zl1sAAAAASUVORK5CYII=");

    private static UsersController Controller(ChatApp.Data.AppDbContext db, Guid userId) => new(db)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"))
            }
        }
    };

    private static async Task<UserResponse> Upload(UsersController controller, byte[] bytes, string mime = "image/png")
    {
        using var stream = new MemoryStream(bytes);
        var result = await controller.UploadAvatar(new FormFile(stream, 0, bytes.Length, "file", "avatar.png") { Headers = new HeaderDictionary(), ContentType = mime }, default);
        return Assert.IsType<UserResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
    }

    private async Task<User> Seed()
    {
        await using var db = fixture.Open();
        var user = new User { Username = Guid.NewGuid().ToString("N"), FullName = "Avatar test", Bio = "Keep my profile" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task Upload_replaces_only_the_current_users_image_and_updates_direct_conversation_profiles()
    {
        var user = await Seed();
        var peer = await Seed();
        string firstUrl;
        await using (var db = fixture.Open()) firstUrl = (await Upload(Controller(db, user.Id), Png)).AvatarUrl!;
        await using (var db = fixture.Open())
        {
            var updated = await Upload(Controller(db, user.Id), Png);
            Assert.NotEqual(firstUrl, updated.AvatarUrl);
            Assert.Equal(user.FullName, updated.FullName);
            Assert.Equal(user.Bio, updated.Bio);
            Assert.Single(await db.UserAvatars.Where(a => a.UserId == user.Id).ToArrayAsync());
            Assert.Null((await db.Users.FindAsync(peer.Id))!.AvatarUrl);
            var image = Assert.IsType<FileContentResult>(await Controller(db, peer.Id).GetAvatar(user.Id, default));
            Assert.Equal("image/png", image.ContentType);
            Assert.Equal(Png, image.FileContents);
            Assert.NotNull(image.EntityTag);
            var conversation = await new ConversationService(db).GetOrCreateDirectConversationAsync(peer.Id, user.Id);
            Assert.Equal(updated.AvatarUrl, conversation.AvatarUrl);
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("svg")]
    [InlineData("audio")]
    public async Task Invalid_uploads_do_not_change_the_saved_avatar(string kind)
    {
        var user = await Seed();
        await using var db = fixture.Open();
        var controller = Controller(db, user.Id);
        var saved = await Upload(controller, Png);
        byte[] invalid = kind switch
        {
            "empty" => [],
            "oversized" => new byte[UserAvatar.MaxBytes + 1],
            "svg" => System.Text.Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'></svg>"),
            _ => "RIFF0000WAVE0000"u8.ToArray()
        };
        await Assert.ThrowsAsync<AppException>(() => Upload(controller, invalid));
        Assert.Equal(saved.AvatarUrl, (await db.Users.FindAsync(user.Id))!.AvatarUrl);
        Assert.Equal(Png, (await db.UserAvatars.SingleAsync(a => a.UserId == user.Id)).Content);
    }

    [Fact]
    public async Task Concurrent_first_uploads_leave_one_avatar_and_inactive_users_images_are_not_served()
    {
        var user = await Seed();
        async Task UploadOnce()
        {
            await using var db = fixture.Open();
            await Upload(Controller(db, user.Id), Png);
        }
        await Task.WhenAll(UploadOnce(), UploadOnce());
        await using var verify = fixture.Open();
        var avatar = await verify.UserAvatars.SingleAsync(a => a.UserId == user.Id);
        var savedUser = await verify.Users.SingleAsync(u => u.Id == user.Id);
        Assert.EndsWith(avatar.Version.ToString("N"), savedUser.AvatarUrl);
        savedUser.IsActive = false;
        await verify.SaveChangesAsync();
        Assert.IsType<NotFoundResult>(await Controller(verify, user.Id).GetAvatar(user.Id, default));
    }

    [Fact]
    public async Task Http_upload_requires_a_session_and_serves_the_saved_image_with_cache_validation()
    {
        var user = await Seed();
        await using (var db = fixture.Open())
        {
            db.RefreshTokens.Add(new RefreshToken { UserId = user.Id, FamilyId = user.Id,
                TokenHash = Guid.NewGuid().ToString(), ExpiresAt = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync();
        }
        const string key = "avatar-integration-only-signing-key-0123456789";
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureLogging(logging => { logging.ClearProviders(); logging.AddConsole(); });
            builder.UseSetting("Redis:Enabled", "false");
            builder.UseSetting("Runtime:Role", "api");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = fixture.ConnectionString,
                ["Jwt:SecretKey"] = key, ["Jwt:Issuer"] = "tests", ["Jwt:Audience"] = "tests",
                ["Cors:AllowedOrigins:0"] = "https://localhost",
                ["Logging:LogLevel:Default"] = "Warning"
            }));
        });
        using var anonymous = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var sender = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var token = new TokenService(Microsoft.Extensions.Options.Options.Create(new JwtOptions
            { SecretKey = key, Issuer = "tests", Audience = "tests" })).GenerateAccessToken(user, user.Id).Token;
        sender.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        MultipartFormDataContent Form()
        {
            var form = new MultipartFormDataContent();
            var content = new ByteArrayContent(Png);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(content, "file", "avatar.png");
            return form;
        }
        using (var form = Form())
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/users/me/avatar", form)).StatusCode);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
        UserResponse profile;
        using (var form = Form())
        {
            var response = await sender.PostAsync("/api/users/me/avatar", form);
            response.EnsureSuccessStatusCode();
            profile = (await response.Content.ReadFromJsonAsync<UserResponse>(options))!;
            Assert.Equal(user.Role, profile.Role);
            Assert.Equal(user.IsFlagged, profile.IsFlagged);
        }
        var image = await anonymous.GetAsync(profile.AvatarUrl);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Png, await image.Content.ReadAsByteArrayAsync());
        using var cached = new HttpRequestMessage(HttpMethod.Get, profile.AvatarUrl);
        cached.Headers.IfNoneMatch.Add(image.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await anonymous.SendAsync(cached)).StatusCode);
        Assert.Equal(profile.AvatarUrl, (await sender.GetFromJsonAsync<UserResponse>("/api/users/me", options))!.AvatarUrl);
    }
}
