namespace Mulse.Ui.Models;

public sealed record DeliveryRoutingViewModel(
    string Mode = "AllMatches",
    string Unmatched = "Skip",
    int? DefaultRouteIndex = null);
