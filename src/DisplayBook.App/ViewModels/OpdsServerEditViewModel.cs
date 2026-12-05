using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DisplayBook.App.Interfaces;
using DisplayBook.App.Models;

namespace DisplayBook.App.ViewModels;

/// <summary>
/// Edits a saved OPDS server: its name, address and sign-in (a user name and password, or an API key). Opened from the
/// servers page with the server's id (<c>opds/server?id=…</c>); saving or cancelling goes back there.
/// </summary>
public sealed partial class OpdsServerEditViewModel(IOpdsServerRepository servers) : ObservableObject
{
	OpdsServer? server;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(SaveCommand))]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial string Name { get; set; } = string.Empty;

	[ObservableProperty]
	public partial string Url { get; set; } = string.Empty;

	[ObservableProperty]
	public partial string UserName { get; set; } = string.Empty;

	[ObservableProperty]
	public partial string Password { get; set; } = string.Empty;

	[ObservableProperty]
	public partial string ApiKey { get; set; } = string.Empty;

	[ObservableProperty]
	public partial string? StatusMessage { get; set; }

	/// <summary>Shows the saved server with this id, or says it's gone (removed meanwhile).</summary>
	public void Load(string serverId)
	{
		server = servers.GetById(serverId);
		if (server is null)
		{
			StatusMessage = "This server is no longer saved.";
			IsLoaded = false;
			return;
		}

		Name = server.Name;
		Url = server.Url;
		UserName = server.Username ?? string.Empty;
		Password = server.Password ?? string.Empty;
		ApiKey = server.ApiKey ?? string.Empty;
		StatusMessage = null;
		IsLoaded = true;
	}

	[RelayCommand(CanExecute = nameof(IsLoaded))]
	async Task SaveAsync()
	{
		if (server is null)
		{
			return;
		}

		string url = Url.Trim();
		if (!OpdsServersViewModel.IsValidHttpUrl(url))
		{
			StatusMessage = "Enter a valid http(s) URL, for example http://192.168.1.10:8080/";
			return;
		}

		string userName = UserName.Trim();
		string apiKey = ApiKey.Trim();
		server.Name = string.IsNullOrWhiteSpace(Name) ? new Uri(url).Host : Name.Trim();
		server.Url = url;
		server.Username = userName.Length == 0 ? null : userName;
		// A password means nothing without a user name, so it isn't kept on its own.
		server.Password = userName.Length == 0 || Password.Length == 0 ? null : Password;
		server.ApiKey = apiKey.Length == 0 ? null : apiKey;
		await servers.UpdateAsync(server.Id, server);
		await Shell.Current.GoToAsync("..");
	}

#pragma warning disable S2325 // A command's method is an instance member.
	[RelayCommand]
	Task CancelAsync() => Shell.Current.GoToAsync("..");
#pragma warning restore S2325
}
