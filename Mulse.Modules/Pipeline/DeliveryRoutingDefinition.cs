namespace Mulse.Modules.Pipeline;

public sealed record DeliveryRoutingDefinition(
    string Mode = "AllMatches",
    string Unmatched = "Skip",
    int? DefaultRouteIndex = null);
