namespace HomeCinema.Models;

/// <summary>Een nog niet gekoppelde groep bestanden en de laatst opgeslagen zoektermen.</summary>
public sealed class BacklogRecord
{
    public Guid Id { get; set; }
    public string GroupJson { get; set; } = "";
    public string Query { get; set; } = "";
    public int? SearchYear { get; set; }
}
