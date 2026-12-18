using Aegis.Cafeteria.Application.Reporting;

namespace Aegis.Cafeteria.Presentation;

public readonly record struct CustomerExpenditure(decimal Total, decimal Card, decimal Cash)
{
    public decimal Credit => Total - Card - Cash;

    public static CustomerExpenditure Calculate(IEnumerable<CustomerMonthlyTransactionView> transactions)
    {
        decimal total = 0, card = 0, cash = 0;
        foreach (var row in transactions)
        {
            // Refunds already carry negative amounts for each tender.
            if (row.Kind is not ("Purchase" or "Refund")) continue;
            total += row.Amount;
            card += row.CafeteriaAccountAmount;
            cash += row.CashAmount;
        }
        return new(total, card, cash);
    }
}
