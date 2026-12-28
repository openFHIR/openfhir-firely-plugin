namespace OpenFhirFirelyPlugin.Pix;

/// <summary>
/// The PIX manager could not be asked, or gave no usable answer. Messages reach API clients, so they never
/// contain identifier values.
/// </summary>
public class PixException : Exception
{
    public PixException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
