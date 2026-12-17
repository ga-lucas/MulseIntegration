namespace Mulse.Ui.Models;

public sealed record ConfigValueViewModel(string Reference, string Value, Guid Revision = default);
