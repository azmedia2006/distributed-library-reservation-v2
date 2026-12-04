namespace Library.WebClient.Configuration;

public sealed class WebClientOptions
{
    public string ApiUrl { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 15;
}
