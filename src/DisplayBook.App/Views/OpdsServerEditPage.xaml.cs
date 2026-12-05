using DisplayBook.App.ViewModels;

namespace DisplayBook.App.Views;

/// <summary>Edits a saved OPDS server and its sign-in; opened as <c>opds/server?id=…</c>.</summary>
public partial class OpdsServerEditPage : ContentPage, IQueryAttributable
{
	readonly OpdsServerEditViewModel viewModel;

	public OpdsServerEditPage(OpdsServerEditViewModel viewModel)
	{
		this.viewModel = viewModel;
		BindingContext = viewModel;
		InitializeComponent();
	}

	internal OpdsServerEditViewModel ViewModel => viewModel;

	public void ApplyQueryAttributes(IDictionary<string, object> query)
	{
		if (query is not null && query.TryGetValue("id", out object? id) && id is string serverId && !string.IsNullOrWhiteSpace(serverId))
		{
			viewModel.Load(serverId);
		}
	}
}
