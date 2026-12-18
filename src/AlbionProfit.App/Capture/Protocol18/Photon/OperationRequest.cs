// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.Protocol18.Photon;

public class OperationRequest
{
    public byte OperationCode { get; }
    public Dictionary<byte, object> Parameters { get; }

    public OperationRequest(byte operationCode, Dictionary<byte, object> parameters)
    {
        OperationCode = operationCode;
        Parameters = parameters;
    }
}