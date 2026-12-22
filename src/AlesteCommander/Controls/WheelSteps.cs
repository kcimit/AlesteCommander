namespace AlesteCommander.Controls;

/// <summary>Turns the mouse wheel into whole steps. Touchpads and fine wheels send many movements that are smaller than one, so these are added up.</summary>
internal struct WheelSteps
{
    private const int Notch = 120;

    private int _rest;

    /// <param name="steps">For one notch of a usual wheel.</param>
    public int Add(int delta, int steps)
    {
        if (Math.Sign(delta) != Math.Sign(_rest)) _rest = 0; // the other way starts anew
        _rest += delta * steps;
        int whole = _rest / Notch;
        _rest %= Notch;
        return whole;
    }
}
