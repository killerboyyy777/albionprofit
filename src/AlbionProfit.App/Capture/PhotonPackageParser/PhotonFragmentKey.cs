// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.PhotonPackageParser;

internal readonly record struct PhotonFragmentKey(short PeerId, int Challenge, byte ChannelId, int StartSequenceNumber);