namespace Backend.Models;

public record ProductRow(int Id, string Name, decimal Price, int Stock);

public record OrderRow(
    int Id,
    string CustomerName,
    string ProductName,
    int Quantity,
    decimal Total,
    DateTime CreatedAt,
    string PaymentStatus);

public record PaymentRow(int OrderId, string CustomerName, decimal Amount, string Status, DateTime UpdatedAt);

public record NewOrder(string CustomerName, int ProductId, int Quantity);
