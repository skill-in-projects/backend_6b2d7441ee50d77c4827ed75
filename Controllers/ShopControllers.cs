using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

[ApiController]
[Route("api/products")]
public class ProductsController(ShopDb db) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<ProductRow>>> GetAll()
    {
        await db.EnsureReadyAsync();
        return Ok(await db.GetProductsAsync());
    }
}

[ApiController]
[Route("api/orders")]
public class OrdersController(ShopDb db) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<OrderRow>>> GetAll()
    {
        await db.EnsureReadyAsync();
        return Ok(await db.GetOrdersAsync());
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<OrderRow>> GetOne(int id)
    {
        await db.EnsureReadyAsync();
        var order = await db.GetOrderAsync(id);
        return order is null ? NotFound(new { error = "Order not found." }) : Ok(order);
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] NewOrder order)
    {
        if (string.IsNullOrWhiteSpace(order.CustomerName)) return BadRequest(new { error = "Enter the customer's name." });
        if (order.Quantity < 1) return BadRequest(new { error = "Quantity must be at least 1." });

        await db.EnsureReadyAsync();
        try
        {
            var id = await db.CreateOrderAsync(order with { CustomerName = order.CustomerName.Trim() });
            return Ok(new { id });
        }
        catch (ShopException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}

[ApiController]
[Route("api/payments")]
public class PaymentsController(ShopDb db) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<PaymentRow>>> GetAll()
    {
        await db.EnsureReadyAsync();
        return Ok(await db.GetPaymentsAsync());
    }

    [HttpPost("{orderId:int}/paid")]
    public async Task<IActionResult> MarkPaid(int orderId)
    {
        await db.EnsureReadyAsync();
        return await db.MarkPaidAsync(orderId) ? Ok(new { id = orderId }) : NotFound(new { error = "Payment not found." });
    }
}
