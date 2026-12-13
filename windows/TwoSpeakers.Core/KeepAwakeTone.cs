namespace TwoSpeakers.Core;

/// <summary>
/// A quiet 20 Hz tone, below what small speakers can reproduce. Some speakers mute their amplifier during
/// silence and swallow the start of the next sound; a constant signal keeps them awake without hiss.
/// </summary>
public readonly struct KeepAwakeTone(int sampleRate)
{
    private readonly int period = sampleRate / 20;

    public float Value(long frame) => 0.004f * MathF.Sin(2 * MathF.PI * (frame % period) / period);
}
