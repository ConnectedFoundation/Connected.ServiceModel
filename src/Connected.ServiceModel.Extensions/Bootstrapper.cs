using Connected.Runtime;
using Connected.ServiceModel.Storage.FileSystem;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using System.Collections.Immutable;

namespace Connected.ServiceModel;

internal sealed class Bootstrapper
	: Startup
{
	/*
	 * Static files are served earlier in the pipeline, so an avatar request that gets this far has no file. Having no
	 * avatar is not an error, and a 404 is reported as one in the browser console.
	 */
	protected override void OnConfigure(IApplicationBuilder app, IWebHostEnvironment env)
	{
		app.Use((context, next) =>
		{
			var request = context.Request;

			// A route an application maps under the path answers for itself
			if (context.GetEndpoint() is null
				&& (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
				&& request.Path.StartsWithSegments(AvatarFileProvider.RootPath))
			{
				context.Response.StatusCode = StatusCodes.Status204NoContent;

				return Task.CompletedTask;
			}

			return next(context);
		});
	}

	protected override async Task<IImmutableList<IFileProvider>> OnQueryStaticFileProviders()
	{
		return await Task.FromResult<IImmutableList<IFileProvider>>([new AvatarFileProvider()]);
	}
}
