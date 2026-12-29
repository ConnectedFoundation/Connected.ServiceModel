using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace Connected.ServiceModel.Tests;

/// <summary>
/// The request for an avatar that the static files, earlier in the pipeline, had no file for.
/// </summary>
[TestClass]
public sealed class MissingAvatarTests
{
	/* What the rest of the pipeline answers, so a request that was passed on can be told apart. */
	private const int PassedOn = StatusCodes.Status418ImATeapot;

	[DataTestMethod]
	[DataRow("GET", "/static/avatar/1b4e28ba.png")]
	[DataRow("HEAD", "/static/avatar/1b4e28ba.png")]
	[DataRow("GET", "/Static/Avatar/1b4e28ba.png")]
	public async Task MissingAvatarHasNoContent(string method, string path)
	{
		Assert.AreEqual(StatusCodes.Status204NoContent, await Status(method, path));
	}

	[DataTestMethod]
	[DataRow("POST", "/static/avatar/1b4e28ba.png")]
	[DataRow("DELETE", "/static/avatar/1b4e28ba.png")]
	[DataRow("GET", "/static/logo.png")]
	[DataRow("GET", "/static/avatars/1b4e28ba.png")]
	[DataRow("GET", "/services/static/avatar/1b4e28ba.png")]
	public async Task OtherRequestsArePassedOn(string method, string path)
	{
		Assert.AreEqual(PassedOn, await Status(method, path));
	}

	[TestMethod]
	public async Task MappedRouteAnswersForItself()
	{
		var endpoint = new Endpoint(null, EndpointMetadataCollection.Empty, "default avatar");

		Assert.AreEqual(PassedOn, await Status("GET", "/static/avatar/default", endpoint));
	}

	[TestMethod]
	public async Task ExistingAvatarIsServedByTheStaticFilesAhead()
	{
		var root = Directory.CreateTempSubdirectory();

		try
		{
			var folder = root.CreateSubdirectory("static").CreateSubdirectory("avatar");

			await File.WriteAllTextAsync(Path.Combine(folder.FullName, "1b4e28ba.png"), "picture");

			await using var host = WebApplication.CreateBuilder().Build();
			using var files = new PhysicalFileProvider(root.FullName);

			var app = ((IApplicationBuilder)host).New();

			/* The order the host builds the pipeline in: static files first, then the startups. */
			app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
			new Bootstrapper().Configure(app, null!);

			using var body = new MemoryStream();
			var context = new DefaultHttpContext { RequestServices = host.Services };

			context.Request.Method = "GET";
			context.Request.Path = "/static/avatar/1b4e28ba.png";
			context.Response.Body = body;

			await app.Build()(context);

			Assert.AreEqual(StatusCodes.Status200OK, context.Response.StatusCode);
			Assert.AreEqual("picture".Length, body.Length);
		}
		finally
		{
			root.Delete(true);
		}
	}

	private static async Task<int> Status(string method, string path, Endpoint? endpoint = null)
	{
		await using var services = new ServiceCollection().BuildServiceProvider();
		var app = new ApplicationBuilder(services);

		new Bootstrapper().Configure(app, null!);

		app.Run(context =>
		{
			context.Response.StatusCode = PassedOn;

			return Task.CompletedTask;
		});

		var context = new DefaultHttpContext();

		context.Request.Method = method;
		context.Request.Path = path;
		context.SetEndpoint(endpoint);

		await app.Build()(context);

		return context.Response.StatusCode;
	}
}
