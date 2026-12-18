using Aegis.Cafeteria.Application.Reporting;
using Aegis.Cafeteria.Presentation;
using Xunit;

namespace Aegis.Cafeteria.UnitTests.Presentation;

public class CustomerExpenditureTests
{
    private static CustomerMonthlyTransactionView Row(string kind, decimal amount, decimal card, decimal cash)
        => new(default, kind, "", amount, card, cash, Guid.Empty);

    [Fact]
    public void CountsEachPurchaseEvenWhenAmountsRepeat()
    {
        var totals = CustomerExpenditure.Calculate([
            Row("Purchase", 250, 250, 0), Row("Purchase", 250, 250, 0), Row("Purchase", 1000, 1000, 0)]);
        Assert.Equal(new CustomerExpenditure(1500, 1500, 0), totals);
        Assert.Equal(0m, totals.Credit);
    }

    [Fact]
    public void NetsRefundsByTenderWithoutCountingAccountAdjustmentsOrPayments()
    {
        var totals = CustomerExpenditure.Calculate([
            Row("Purchase", 1000, 500, 300), Row("Refund", -250, -100, -50),
            Row("Payment", 200, 0, 100), Row("Stipend Deduction", 500, 500, 0),
            Row("Allocation", 14300, 0, 0), Row("Prior Period Refund Credit", -50, -50, 0)]);
        Assert.Equal(new CustomerExpenditure(750, 400, 250), totals);
        Assert.Equal(100m, totals.Credit);
        Assert.Equal(default(CustomerExpenditure), CustomerExpenditure.Calculate([]));
    }
}
