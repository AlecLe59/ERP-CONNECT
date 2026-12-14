namespace ErpConnect.Connectors.Tests;

/// <summary>
/// Tests qui mesurent le tas géré (GC.GetTotalMemory, valeur de tout le processus) et tests qui
/// allouent volontairement beaucoup (réponses surdimensionnées). Ils tournent seuls, après les
/// autres, pour qu'aucune allocation parallèle ne fausse les mesures de lecture en flux.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MemoryMeasurementCollection
{
    public const string Name = "Mesures mémoire (non parallèle)";
}
