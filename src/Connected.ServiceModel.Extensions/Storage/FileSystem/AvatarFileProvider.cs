using Connected.Authentication;
using Connected.ServiceModel.Storage.Dtos;
using Connected.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Connected.ServiceModel.Storage.FileSystem;

internal sealed class AvatarFileProvider
	: IFileProvider
{
	internal const string RootPath = "/static/avatar";
	public IDirectoryContents GetDirectoryContents(string subpath)
	{
		throw new NotImplementedException();
	}

	public IFileInfo GetFileInfo(string subpath)
	{
		if (!subpath.StartsWith(RootPath, StringComparison.OrdinalIgnoreCase))
			return new NotFoundFileInfo(subpath);

		using var scope = Scope.Create().WithSystemIdentity().Result;
		var fileService = scope.ServiceProvider.GetRequiredService<IFileService>();

		var dto = new Dto<IFileDto>().Value;

		dto.Directory = Path.GetDirectoryName(subpath);
		dto.FileName = Path.GetFileName(subpath);

		var file = fileService.SelectMetaData(dto).Result;

		if (file is null)
			return new NotFoundFileInfo(subpath);

		var info = new PhysicalFileInfo(file);

		// It is answered like a user without an avatar, so this is the only trace of a lost file
		if (!info.Exists)
			scope.ServiceProvider.GetService<ILogger<AvatarFileProvider>>()?.LogWarning("The avatar '{Path}' is recorded but its file is missing.", subpath);

		return info;
	}

	public IChangeToken Watch(string filter)
	{
		throw new NotImplementedException();
	}
}
