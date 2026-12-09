using GastosApi.Dtos;
using GastosApi.Models;
using GastosApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace GastosApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ExpensesController : ControllerBase
{
    private readonly IExpenseService _service;
    private readonly CategorySuggestionService _suggestionService;
    private readonly ExpenseAnalyticsService _analyticsService;
    private readonly RecurringExpenseService _recurringService;

    public ExpensesController(
        IExpenseService service,
        CategorySuggestionService suggestionService,
        ExpenseAnalyticsService analyticsService,
        RecurringExpenseService recurringService)
    {
        _service = service;
        _suggestionService = suggestionService;
        _analyticsService = analyticsService;
        _recurringService = recurringService;
    }

    private int GetUserId() =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] int? month,
        [FromQuery] int? year,
        [FromQuery] string? category,
        [FromQuery] int? week,
        [FromQuery] string? paidBy,
        [FromQuery] bool? paid,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        await _recurringService.GenerateDueExpensesAsync(GetUserId());
        var expenses = await _service.GetAllAsync(GetUserId(), month, year, category, week, paidBy, paid, page, pageSize);
        return Ok(expenses);
    }

    [HttpPost]
    public async Task<IActionResult> Create(ExpenseDto dto)
    {
        var expense = await _service.CreateAsync(GetUserId(), dto);
        return CreatedAtAction(nameof(GetAll), new { id = expense.Id }, expense);
    }

    [HttpPatch("{id}")]
    public async Task<IActionResult> Update(int id, ExpenseDto dto)
    {
        var success = await _service.UpdateAsync(GetUserId(), id, dto);
        if (!success) return NotFound();
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var success = await _service.DeleteAsync(GetUserId(), id);
        if (!success) return NotFound();
        return NoContent();
    }

    [HttpGet("summary")]
    public async Task<IActionResult> GetSummary(
        [FromQuery] int? month,
        [FromQuery] int? year,
        [FromQuery] string? category,
        [FromQuery] int? week,
        [FromQuery] string? paidBy,
        [FromQuery] bool? paid)
    {
        var summary = await _service.GetSummaryAsync(GetUserId(), month, year, category, week, paidBy, paid);
        return Ok(summary);
    }

    [HttpPost("suggest-categories")]
    public async Task<IActionResult> SuggestCategories(CategorySuggestionRequest request, CancellationToken ct)
    {
        var suggestions = await _suggestionService.SuggestAsync(GetUserId(), request.Descriptions, ct);
        return Ok(suggestions);
    }

    [HttpPost("bulk-import")]
    public async Task<IActionResult> BulkImport(BulkImportDto dto)
    {
        var userId = GetUserId();
        var created = new List<Expense>();

        foreach (var expenseDto in dto.Expenses)
        {
            created.Add(await _service.CreateAsync(userId, expenseDto));
        }

        return Ok(created);
    }

    [HttpPost("normalize-categories")]
    public async Task<IActionResult> NormalizeCategories()
    {
        var changed = await _service.NormalizeCategoriesAsync(GetUserId());
        return Ok(new { changed });
    }

    [HttpGet("compare-months")]
    public async Task<IActionResult> CompareMonths()
    {
        var (current, previous) = await _analyticsService.CompareMonthsAsync(GetUserId());
        return Ok(new { current, previous });
    }

    [HttpGet("streak")]
    public async Task<IActionResult> GetStreak()
    {
        var streak = await _analyticsService.GetStreakAsync(GetUserId());
        return Ok(new { streak });
    }

    [HttpGet("check-duplicates")]
    public async Task<IActionResult> CheckDuplicates([FromQuery] DateTime from, [FromQuery] DateTime to)
    {
        var userId = GetUserId();
        var existing = await _service.GetAllAsync(userId, null, null, null, null, null, null, page: 1, pageSize: int.MaxValue);

        var inRange = existing.Items
            .Where(e => e.Date >= from && e.Date <= to)
            .Select(e => new { e.Description, e.Amount, Date = e.Date.Date })
            .ToList();

        return Ok(inRange);
    }
}