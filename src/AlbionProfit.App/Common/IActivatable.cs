namespace AlbionProfit.App.Common;

/// <summary>View models that defer their first data load until their module is shown.</summary>
public interface IActivatable
{
    void Activate();
}
