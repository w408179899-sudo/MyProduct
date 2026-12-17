namespace Wow.Core.Hunting;

// An account owns one store. Only durable business intent belongs here, never input or live snapshots.
internal interface IWorkflowStore
{
    T? Read<T>(string key) where T : class;
    void Save<T>(string key, T value) where T : class;
    void Clear(string key);
    bool PredatesManualStart(string key) => false;
}
