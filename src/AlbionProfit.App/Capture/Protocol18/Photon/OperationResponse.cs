// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.Protocol18.Photon;

public class OperationResponse
{
    public byte OperationCode { get; }
    public short ReturnCode { get; }
    public string DebugMessage { get; }
    public Dictionary<byte, object> Parameters { get; }

    public OperationResponse(byte operationCode, short returnCode, string debugMessage, Dictionary<byte, object> parameters)
    {
        OperationCode = operationCode;
        ReturnCode = returnCode;
        DebugMessage = debugMessage;
        Parameters = parameters;
    }
}