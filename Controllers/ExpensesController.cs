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
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        if (from > to)
            return BadRequest(new { message = "A data inicial não pode ser depois da data final." });

        await _recurringService.GenerateDueExpensesAsync(GetUserId());
        var expenses = await _service.GetAllAsync(GetUserId(), month, year, category, week, paidBy, paid, page, pageSize, from, to);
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
        [FromQuery] bool? paid,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to)
    {
        if (from > to)
            return BadRequest(new { message = "A data inicial não pode ser depois da data final." });

        var summary = await _service.GetSummaryAsync(GetUserId(), month, year, category, week, paidBy, paid, from, to);
        return Ok(summary);
    }

    [HttpPost("suggest-categories")]
    public async Task<IActionResult> SuggestCategories(CategorySuggestionRequest request, CancellationToken ct)
    {
        var suggestions = await _suggestionService.SuggestAsync(GetUserId(), request.Descriptions, ct);
        return Ok(suggestions);
    }

    [HttpPost("uncategorized/suggest")]
    public async Task<IActionResult> SuggestForUncategorized(CancellationToken ct)
    {
        return Ok(await _suggestionService.SuggestForUncategorizedAsync(GetUserId(), ct));
    }

    [HttpPost("uncategorized/apply")]
    public async Task<IActionResult> ApplyCategories(ApplyCategoriesRequest request)
    {
        if (request.Items.Count > 500 || request.Items.Sum(i => i.ExpenseIds.Count) > 5000)
            return BadRequest(new { message = "Muitos gastos de uma vez. Aplique em partes." });

        var updated = await _service.ApplyCategoriesAsync(GetUserId(),
            request.Items.Select(i => ((IReadOnlyCollection<int>)i.ExpenseIds, i.Category)));
        return Ok(new { updated });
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
        if (from > to)
            return BadRequest(new { message = "A data inicial não pode ser depois da data final." });

        var existing = await _service.GetAllAsync(GetUserId(), null, null, null, null, null, null,
            page: 1, pageSize: int.MaxValue, from: from, to: to);

        var inRange = existing.Items
            .Select(e => new { e.Description, e.Amount, Date = e.Date.ToString("yyyy-MM-dd") })
            .ToList();

        return Ok(inRange);
    }
}