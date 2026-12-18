// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.PhotonPackageParser;

internal enum CommandType
{
    Disconnect = 4,
    SendReliable = 6,
    SendUnreliable = 7,
    SendFragment = 8
}