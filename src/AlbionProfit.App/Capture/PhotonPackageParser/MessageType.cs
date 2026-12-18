// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.PhotonPackageParser;

internal enum MessageType
{
    OperationRequest = 2,
    OperationResponse = 3,
    Event = 4
}