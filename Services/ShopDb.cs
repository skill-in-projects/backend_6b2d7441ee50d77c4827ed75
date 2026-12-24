using Backend.Models;
using Npgsql;

namespace Backend.Services;

// Keeps the Split Shop tables: products (stock), orders and payments.
public class ShopDb
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS public.products (
            id serial PRIMARY KEY,
            name text NOT NULL,
            price numeric(10,2) NOT NULL,
            stock integer NOT NULL
        );
        CREATE TABLE IF NOT EXISTS public.orders (
            id serial PRIMARY KEY,
            customer_name text NOT NULL,
            product_id integer NOT NULL REFERENCES public.products(id),
            quantity integer NOT NULL,
            total numeric(10,2) NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS public.payments (
            order_id integer PRIMARY KEY REFERENCES public.orders(id),
            amount numeric(10,2) NOT NULL,
            status text NOT NULL,
            updated_at timestamptz NOT NULL DEFAULT now()
        );
        INSERT INTO public.products (name, price, stock)
        SELECT v.name, v.price, v.stock FROM (VALUES
            ('Ceramic mug', 12.50, 40),
            ('Linen cushion', 28.00, 15),
            ('Oak serving board', 45.00, 6),
            ('Glass vase', 19.90, 22)
        ) AS v(name, price, stock)
        WHERE NOT EXISTS (SELECT 1 FROM public.products);
        INSERT INTO public.orders (customer_name, product_id, quantity, total)
        SELECT v.customer, p.id, v.qty, p.price * v.qty FROM (VALUES
            ('Maya Lind', 'Ceramic mug', 2),
            ('Tom Reyes', 'Linen cushion', 1),
            ('Priya Shah', 'Glass vase', 3)
        ) AS v(customer, product, qty)
        JOIN public.products p ON p.name = v.product
        WHERE NOT EXISTS (SELECT 1 FROM public.orders);
        INSERT INTO public.payments (order_id, amount, status)
        SELECT o.id, o.total, CASE WHEN o.id % 2 = 0 THEN 'Paid' ELSE 'Awaiting payment' END
        FROM public.orders o
        WHERE NOT EXISTS (SELECT 1 FROM public.payments);
        """;

    private const string OrderSelectSql = """
        SELECT o.id, o.customer_name, p.name, o.quantity, o.total, o.created_at, COALESCE(pay.status, 'Unpaid')
        FROM public.orders o
        JOIN public.products p ON p.id = o.product_id
        LEFT JOIN public.payments pay ON pay.order_id = o.id
        """;

    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _ready;

    public ShopDb(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Database connection string not found");
    }

    // Creates the tables and sample data the first time a request needs them.
    public async Task EnsureReadyAsync()
    {
        if (_ready) return;
        await _schemaLock.WaitAsync();
        try
        {
            if (_ready) return;
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(SchemaSql, conn);
            await cmd.ExecuteNonQueryAsync();
            _ready = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    public async Task<List<ProductRow>> GetProductsAsync()
    {
        var products = new List<ProductRow>();
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT id, name, price, stock FROM public.products ORDER BY name", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            products.Add(new ProductRow(reader.GetInt32(0), reader.GetString(1), reader.GetDecimal(2), reader.GetInt32(3)));
        }
        return products;
    }

    public async Task<List<OrderRow>> GetOrdersAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(OrderSelectSql + " ORDER BY o.id DESC", conn);
        return await ReadOrdersAsync(cmd);
    }

    public async Task<OrderRow?> GetOrderAsync(int id)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(OrderSelectSql + " WHERE o.id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (await ReadOrdersAsync(cmd)).FirstOrDefault();
    }

    // Takes stock and saves the order and its payment in one transaction, so both happen or neither does.
    public async Task<int> CreateOrderAsync(NewOrder order)
    {
        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using var productCmd = new NpgsqlCommand(
            "SELECT name, price, stock FROM public.products WHERE id = @id FOR UPDATE", conn, tx);
        productCmd.Parameters.AddWithValue("id", order.ProductId);
        await using (var productReader = await productCmd.ExecuteReaderAsync())
        {
            if (!await productReader.ReadAsync()) throw new ShopException("That product does not exist.");
            var price = productReader.GetDecimal(1);
            var stock = productReader.GetInt32(2);
            if (stock < order.Quantity) throw new ShopException($"Only {stock} left in stock.");
            productReader.Close();

            await using var stockCmd = new NpgsqlCommand(
                "UPDATE public.products SET stock = stock - @qty WHERE id = @id", conn, tx);
            stockCmd.Parameters.AddWithValue("qty", order.Quantity);
            stockCmd.Parameters.AddWithValue("id", order.ProductId);
            await stockCmd.ExecuteNonQueryAsync();

            await using var orderCmd = new NpgsqlCommand(
                "INSERT INTO public.orders (customer_name, product_id, quantity, total) VALUES (@name, @product, @qty, @total) RETURNING id", conn, tx);
            orderCmd.Parameters.AddWithValue("name", order.CustomerName);
            orderCmd.Parameters.AddWithValue("product", order.ProductId);
            orderCmd.Parameters.AddWithValue("qty", order.Quantity);
            orderCmd.Parameters.AddWithValue("total", price * order.Quantity);
            var orderId = (int)(await orderCmd.ExecuteScalarAsync())!;

            await using var paymentCmd = new NpgsqlCommand(
                "INSERT INTO public.payments (order_id, amount, status) VALUES (@id, @amount, 'Awaiting payment')", conn, tx);
            paymentCmd.Parameters.AddWithValue("id", orderId);
            paymentCmd.Parameters.AddWithValue("amount", price * order.Quantity);
            await paymentCmd.ExecuteNonQueryAsync();

            await tx.CommitAsync();
            return orderId;
        }
    }

    public async Task<List<PaymentRow>> GetPaymentsAsync()
    {
        var payments = new List<PaymentRow>();
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT pay.order_id, o.customer_name, pay.amount, pay.status, pay.updated_at
            FROM public.payments pay
            JOIN public.orders o ON o.id = pay.order_id
            ORDER BY pay.order_id DESC
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            payments.Add(new PaymentRow(reader.GetInt32(0), reader.GetString(1), reader.GetDecimal(2), reader.GetString(3), reader.GetDateTime(4)));
        }
        return payments;
    }

    public async Task<bool> MarkPaidAsync(int orderId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE public.payments SET status = 'Paid', updated_at = now() WHERE order_id = @id", conn);
        cmd.Parameters.AddWithValue("id", orderId);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static async Task<List<OrderRow>> ReadOrdersAsync(NpgsqlCommand cmd)
    {
        var orders = new List<OrderRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            orders.Add(new OrderRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetDecimal(4),
                reader.GetDateTime(5),
                reader.GetString(6)));
        }
        return orders;
    }
}

// An error the user should see as a message (for example, not enough stock).
public class ShopException(string message) : Exception(message);
