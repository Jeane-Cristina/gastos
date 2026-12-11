using GastosApi.Dtos;
using GastosApi.Models;

namespace GastosApi.Services;

public interface IExpenseService
{
    Task<PagedResult<Expense>> GetAllAsync(int userId, int? month, int? year, string? category, int? week, string? paidBy, bool? paid, int page, int pageSize, DateTime? from = null, DateTime? to = null);
    Task<Expense> CreateAsync(int userId, ExpenseDto dto);
    Task<bool> UpdateAsync(int userId, int id, ExpenseDto dto);
    Task<bool> DeleteAsync(int userId, int id);
    Task<int> NormalizeCategoriesAsync(int userId);
    Task<int> ApplyCategoriesAsync(int userId, IEnumerable<(IReadOnlyCollection<int> ExpenseIds, string Category)> items);
    Task<List<CategorySummaryDto>> GetSummaryAsync(int userId, int? month, int? year, string? category, int? week, string? paidBy, bool? paid, DateTime? from = null, DateTime? to = null);
}