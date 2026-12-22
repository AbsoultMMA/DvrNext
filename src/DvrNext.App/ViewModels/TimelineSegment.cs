namespace DvrNext.App.ViewModels;

/// <summary>Segmento da linha do tempo em fração do período (0..1). Kind: 0 normal, 1 alarme, 2 movimento.</summary>
public readonly record struct TimelineSegment(double Start, double End, int Kind, int Slot);
