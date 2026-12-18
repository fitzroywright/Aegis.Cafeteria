using Aegis.Cafeteria.Application.Reporting;
using Aegis.Cafeteria.Presentation;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Aegis.Cafeteria.UI.Linux;

/// <summary>Read-only second-monitor customer display. It intentionally omits private identifiers.</summary>
public sealed class CustomerDisplayWindow : Window
{
    private readonly Image photo = new() { Width = 210, Height = 220, Stretch = Stretch.Uniform };
    private readonly TextBlock customerName = new() { FontSize = 30, FontWeight = FontWeight.Bold };
    private readonly TextBlock eligibility = new() { FontSize = 15, FontWeight = FontWeight.Bold };
    private readonly TextBlock period = new() { FontSize = 14 };
    private readonly TextBlock creditLimit = ValueText();
    private readonly TextBlock available = ValueText();
    private readonly TextBlock subsidy = ValueText();
    private readonly TextBlock employeeFunded = ValueText();
    private readonly TextBlock debt = ValueText();
    private readonly TextBlock employeeAmountDue = ValueText();
    private readonly TextBlock historyTitle = new() { FontSize = 20, FontWeight = FontWeight.Bold };
    private readonly StackPanel history = new();
    private readonly Border totals = new() { Background = new SolidColorBrush(Color.Parse("#182D44")) };
    private readonly TextBlock expenditure = ValueText();
    private readonly TextBlock payroll = ValueText();
    private readonly TextBlock clock = new() { FontSize = 76, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Control customerPanel;

    public CustomerDisplayWindow()
    {
        Title = "Cafeteria - Customer Display";
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.Parse("#F4F7FA"));
        customerPanel = BuildLayout();
        Content = new Grid { Children = { customerPanel, clock } };
        clockTimer.Tick += (_, _) => UpdateClock();
        Closed += (_, _) => clockTimer.Stop();
        ClearCustomer();
    }

    public void PlaceOn(PixelRect workingArea, double scaling)
    {
        Position = workingArea.Position;
        Width = workingArea.Width / Math.Max(1d, scaling);
        Height = workingArea.Height / Math.Max(1d, scaling);
    }

    public void ShowCustomer(CustomerAccountView account, bool historyLoaded)
    {
        clockTimer.Stop();
        clock.IsVisible = false;
        customerPanel.IsVisible = true;
        var summary = CustomerExpenditure.Calculate(account.Transactions);
        expenditure.Text = historyLoaded ? Money(summary.Total) : "…";
        payroll.Text = Money(Math.Max(0m, account.Period.EmployeeFundedAllocation - account.FinancialStatus.NonSubsidyAmountRemaining));
        customerName.Text = account.Customer.Name;
        eligibility.Text = account.Customer.IsCashCustomer ? "CASH CUSTOMER" : account.Customer.IsEligibleForCredit ? "ELIGIBLE FOR CAFETERIA CREDIT" : "CASH PURCHASES ONLY";
        period.Text = account.Customer.IsCashCustomer ? "Cash customer" : $"Current cafeteria period: {new DateTime(account.Period.Year, account.Period.Month, 1):MMMM yyyy}";
        if (account.Customer.IsEligibleForCredit && !account.Customer.IsCashCustomer)
        {
            creditLimit.Text = Money(account.FinancialStatus.CreditLimit);
            available.Text = Money(account.FinancialStatus.TotalAvailableToSpend);
            subsidy.Text = Money(account.FinancialStatus.SubsidyAmountRemaining);
            employeeFunded.Text = Money(account.FinancialStatus.NonSubsidyAmountRemaining);
            debt.Text = Money(account.FinancialStatus.CarriedForwardDebt);
            employeeAmountDue.Text = Money(account.FinancialStatus.EmployeeAmountDue);
        }
        else
        {
            creditLimit.Text = available.Text = subsidy.Text = payroll.Text = employeeFunded.Text = debt.Text = employeeAmountDue.Text = expenditure.Text = "—";
        }
        SetPhoto(account.Customer.Photo);
        historyTitle.Text = $"Transactions — {new DateTime(account.Period.Year, account.Period.Month, 1):MMMM yyyy}";
        history.Children.Clear();
        totals.IsVisible = historyLoaded && account.Transactions.Count > 0;
        totals.Child = TableRow(true, "", "", "Purchases less refunds", Money(summary.Total), Money(summary.Card), Money(summary.Cash), Money(summary.Credit));
        if (!historyLoaded || account.Transactions.Count == 0)
            history.Children.Add(new TextBlock { Text = historyLoaded ? "No transactions this month." : "Loading transactions…" });
        foreach (var row in account.Transactions)
        {
            bool payment = row.Kind.Equals("Payment", StringComparison.OrdinalIgnoreCase);
            decimal due = payment ? row.OutstandingBalanceBefore ?? row.Amount : row.Amount;
            decimal balance = payment ? row.OutstandingBalanceAfter ?? Math.Max(0m, due - row.CashAmount)
                : due - row.CafeteriaAccountAmount - row.CashAmount;
            history.Children.Add(TableRow(false, row.OccurredAt.LocalDateTime.ToString("M/d/yyyy h:mm tt"),
                row.Kind, row.Description, Money(due), payment ? "" : Money(row.CafeteriaAccountAmount),
                Money(row.CashAmount), Money(balance)));
        }
    }

    public void ClearCustomer()
    {
        history.Children.Clear();
        totals.Child = null;
        if (photo.Source is Bitmap old) old.Dispose();
        photo.Source = null;
        customerPanel.IsVisible = false;
        clock.IsVisible = true;
        UpdateClock();
        clockTimer.Start();
    }

    private Control BuildLayout()
    {
        var root = new Grid { Margin = new Thickness(40), RowSpacing = 24 };
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
        root.Children.Add(new TextBlock { Text = "CAFETERIA", FontSize = 18, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#1F6FBE")) });

        var card = new Border { Background = Brushes.White, Padding = new Thickness(28), CornerRadius = new CornerRadius(8) };
        var identity = new Grid { ColumnSpacing = 28 };
        identity.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        identity.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
        identity.Children.Add(photo);
        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(customerName); details.Children.Add(eligibility); details.Children.Add(period);
        var finance = new UniformGrid { Columns = 4, Rows = 2, Margin = new Thickness(0, 12, 0, 0) };
        AddMetric(finance, 0, "CREDIT LIMIT", creditLimit);
        AddMetric(finance, 1, "AVAILABLE TO SPEND", available);
        AddMetric(finance, 2, "SUBSIDY REMAINING", subsidy);
        AddMetric(finance, 3, "EMPLOYEE-FUNDED REMAINING", employeeFunded);
        AddMetric(finance, 4, "DEBT BROUGHT FORWARD", debt);
        AddMetric(finance, 5, "OUTSTANDING BALANCE", employeeAmountDue);
        AddMetric(finance, 6, "FROM NEXT PAYCHECK", payroll);
        AddMetric(finance, 7, "TOTAL EXPENDITURE", expenditure);
        details.Children.Add(finance);
        Grid.SetColumn(details, 1); identity.Children.Add(details); card.Child = identity;
        Grid.SetRow(card, 1); root.Children.Add(card);

        var historyCard = new Border { Background = Brushes.White, Padding = new Thickness(24), CornerRadius = new CornerRadius(8) };
        var historyGrid = new Grid { RowSpacing = 10 };
        historyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        historyGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
        historyGrid.RowDefinitions.Insert(1, new RowDefinition(GridLength.Auto));
        historyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        historyGrid.Children.Add(historyTitle);
        var header = TableRow(true, "Date", "Transaction type", "Description", "Amount due", "From card", "Cash payment", "Balance");
        Grid.SetRow(header, 1);
        historyGrid.Children.Add(header);
        var scroll = new ScrollViewer { Content = history, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2);
        historyGrid.Children.Add(scroll);
        Grid.SetRow(totals, 3);
        historyGrid.Children.Add(totals);
        historyCard.Child = historyGrid;
        Grid.SetRow(historyCard, 2); root.Children.Add(historyCard);
        return root;
    }

    private static void AddMetric(UniformGrid grid, int column, string caption, TextBlock value)
    {
        var stack = new StackPanel { Spacing = 3, Margin = new Thickness(0, 4, 6, 6) };
        stack.Children.Add(new TextBlock { Text = caption, FontSize = 12, FontWeight = FontWeight.Bold });
        stack.Children.Add(value);
        grid.Children.Add(stack);
    }

    private void SetPhoto(byte[]? bytes)
    {
        if (photo.Source is Bitmap old) old.Dispose();
        photo.Source = null;
        if (bytes is null || bytes.Length == 0) return;
        try { using var stream = new MemoryStream(bytes); photo.Source = new Bitmap(stream); } catch { }
    }

    private static TextBlock ValueText() => new() { FontSize = 22, FontWeight = FontWeight.Bold };
    private static string Money(decimal value) => value.ToString("C2");

    private void UpdateClock() => clock.Text = DateTime.Now.ToString("h:mm:ss tt");

    public void ShowHistoryError()
    {
        history.Children.Clear();
        history.Children.Add(new TextBlock { Text = "Transaction history unavailable." });
        totals.IsVisible = false;
        expenditure.Text = "—";
    }

    private static Grid TableRow(bool emphasis, params string[] values)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("16*,15*,23*,12*,11*,12*,11*"),
            Background = emphasis ? new SolidColorBrush(Color.Parse("#182D44")) : Brushes.White
        };
        for (int i = 0; i < values.Length; i++)
        {
            var cell = new TextBlock
            {
                Text = values[i], Margin = new Thickness(6, 9),
                FontWeight = emphasis ? FontWeight.Bold : FontWeight.Normal,
                Foreground = emphasis ? Brushes.White : Brushes.Black,
                TextAlignment = i >= 3 ? TextAlignment.Right : TextAlignment.Left,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return grid;
    }
}
