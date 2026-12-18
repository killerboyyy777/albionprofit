// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.Protocol18.Photon;

public class EventData
{
    public byte Code { get; }
    public Dictionary<byte, object> Parameters { get; }

    public EventData(byte code, Dictionary<byte, object> parameters)
    {
        Code = code;
        Parameters = parameters;
    }
}