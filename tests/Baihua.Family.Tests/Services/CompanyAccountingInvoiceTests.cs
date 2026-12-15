using Baihua.Contracts.CompanyAccounting;
using Baihua.Data.Entities;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I5：发票 CRUD、金额补齐与校验、唯一号、作废/红冲、关联流水与待办联动。</summary>
public class CompanyAccountingInvoiceTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    // ---------------- 金额补齐与校验 ----------------

    [Fact]
    public async Task CreateInvoice_FillsMissingAmountsFromAnyProvidedField()
    {
        // 只填不含税 + 税率
        var a = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-1";
            r.AmountExclTax = 100m;
            r.TaxRate = 0.13m;
        }));
        Assert.Equal(100m, a.AmountExclTax);
        Assert.Equal(13m, a.TaxAmount);
        Assert.Equal(113m, a.TotalAmount);
        Assert.Equal(CompanyInvoiceStatuses.Valid, a.Status);

        // 只填价税合计 + 税率（反推不含税）
        var b = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-2";
            r.AmountExclTax = null;
            r.TotalAmount = 113m;
            r.TaxRate = 0.13m;
        }));
        Assert.Equal(100m, b.AmountExclTax);
        Assert.Equal(13m, b.TaxAmount);
        Assert.Equal(113m, b.TotalAmount);

        // 价税合计除不尽时按分四舍五入，税额 = 合计 − 不含税
        var c = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-3";
            r.AmountExclTax = null;
            r.TotalAmount = 100m;
            r.TaxRate = 0.13m;
        }));
        Assert.Equal(88.50m, c.AmountExclTax);
        Assert.Equal(11.50m, c.TaxAmount);
        Assert.Equal(100m, c.TotalAmount);

        // 只填税额 + 税率（反推不含税）
        var d = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-4";
            r.AmountExclTax = null;
            r.TaxAmount = 13m;
            r.TaxRate = 0.13m;
        }));
        Assert.Equal(100m, d.AmountExclTax);
        Assert.Equal(13m, d.TaxAmount);
        Assert.Equal(113m, d.TotalAmount);

        // 填两项推第三项（不再按税率反算）
        var e = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-5";
            r.AmountExclTax = 100m;
            r.TaxAmount = 6m;
            r.TaxRate = 0.06m;
        }));
        Assert.Equal(106m, e.TotalAmount);

        var f = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-6";
            r.AmountExclTax = 100m;
            r.TaxAmount = null;
            r.TotalAmount = 106m;
            r.TaxRate = 0.06m;
        }));
        Assert.Equal(6m, f.TaxAmount);

        var g = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-7";
            r.AmountExclTax = null;
            r.TaxAmount = 6m;
            r.TotalAmount = 106m;
            r.TaxRate = 0.06m;
        }));
        Assert.Equal(100m, g.AmountExclTax);

        // 不含税金额 × 税率四舍五入到分
        var h = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "A-8";
            r.AmountExclTax = 99.99m;
            r.TaxRate = 0.13m;
        }));
        Assert.Equal(13.00m, h.TaxAmount);
        Assert.Equal(112.99m, h.TotalAmount);
    }

    [Fact]
    public async Task CreateInvoice_ValidatesAmountCombinationsAndSigns()
    {
        // 三项都填：容差 ±0.01 内允许
        var okLow = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-1";
            r.AmountExclTax = 100m;
            r.TaxAmount = 13m;
            r.TotalAmount = 112.99m;
        }));
        Assert.Equal(112.99m, okLow.TotalAmount);
        var okHigh = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-2";
            r.AmountExclTax = 100m;
            r.TaxAmount = 13m;
            r.TotalAmount = 113.01m;
        }));
        Assert.Equal(113.01m, okHigh.TotalAmount);

        // 超出容差
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-3";
            r.AmountExclTax = 100m;
            r.TaxAmount = 13m;
            r.TotalAmount = 113.02m;
        })));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-4";
            r.AmountExclTax = 100m;
            r.TaxAmount = 13m;
            r.TotalAmount = 112.98m;
        })));

        // 一项都没填
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-5";
            r.AmountExclTax = null;
        })));

        // 税率为 0 只填税额无法反推
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-6";
            r.AmountExclTax = null;
            r.TaxAmount = 10m;
            r.TaxRate = 0m;
        })));

        // 零金额 / 符号混用
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-7";
            r.AmountExclTax = 0m;
            r.TaxRate = 0m;
        })));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-8";
            r.AmountExclTax = 100m;
            r.TotalAmount = -113m;
            r.TaxAmount = null;
        })));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-9";
            r.AmountExclTax = 100m;
            r.TaxAmount = -13m;
            r.TotalAmount = null;
        })));
        // 不含税为 0 但税额非 0：无法成立
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-13";
            r.AmountExclTax = 0m;
            r.TaxAmount = 10m;
            r.TotalAmount = null;
        })));

        // 税率范围
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-10";
            r.TaxRate = -0.01m;
        })));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-11";
            r.TaxRate = 1.01m;
        })));

        // 税额为 0 且不含税为负：符号校验不应误伤（0 视为同号）
        var exemptRed = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "T-12";
            r.AmountExclTax = -100m;
            r.TaxRate = 0m;
        }));
        Assert.Equal(-100m, exemptRed.TotalAmount);
        Assert.Equal(0m, exemptRed.TaxAmount);
    }

    [Fact]
    public async Task CreateInvoice_RedInvoiceAllowsAllNegativeAmounts()
    {
        // 仅价税合计为负：按税率反推负数
        var a = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "R-1";
            r.AmountExclTax = null;
            r.TotalAmount = -113m;
            r.TaxRate = 0.13m;
        }));
        Assert.Equal(-100m, a.AmountExclTax);
        Assert.Equal(-13m, a.TaxAmount);
        Assert.Equal(-113m, a.TotalAmount);
        Assert.Equal(CompanyInvoiceStatuses.Valid, a.Status);

        // 仅不含税为负
        var b = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "R-2";
            r.AmountExclTax = -100m;
            r.TaxRate = 0.06m;
        }));
        Assert.Equal(-6m, b.TaxAmount);
        Assert.Equal(-106m, b.TotalAmount);

        // 三项全负且一致
        var c = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "R-3";
            r.AmountExclTax = -100m;
            r.TaxAmount = -13m;
            r.TotalAmount = -113m;
            r.Note = "红冲原票";
        }));
        Assert.Equal(-113m, c.TotalAmount);
        Assert.Equal(CompanyInvoiceStatuses.Valid, c.Status);

        // 全负但合计不一致超过容差
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "R-4";
            r.AmountExclTax = -100m;
            r.TaxAmount = -13m;
            r.TotalAmount = -113.02m;
        })));
    }

    [Fact]
    public async Task CreateInvoice_ValidatesFieldsNormalizesAndDefaults()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r => r.Number = "  ")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r => r.Number = new string('9', 41))));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r => r.CounterpartyName = " ")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r => r.Direction = "both")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r => r.Kind = "vat")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r => r.Status = "draft")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r => r.IssueDate = new DateTime(1999, 12, 31))));

        var saved = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "  N-1  ";
            r.InvoiceCode = "  033002100111  ";
            r.CounterpartyName = "  客户乙  ";
            r.CounterpartyTaxNo = "  91330100XXXX  ";
            r.ItemName = "  咨询服务  ";
            r.Note = "  首期款  ";
            r.IssueDate = new DateTime(2026, 12, 5, 14, 30, 0);
            r.Direction = "OUTPUT";
            r.Kind = " Special ";
            r.Deductible = true;
            r.AmountExclTax = 1000m;
            r.TaxRate = 0.06m;
        }));
        Assert.Equal("N-1", saved.Number);
        Assert.Equal("033002100111", saved.InvoiceCode);
        Assert.Equal("客户乙", saved.CounterpartyName);
        Assert.Equal("91330100XXXX", saved.CounterpartyTaxNo);
        Assert.Equal("咨询服务", saved.ItemName);
        Assert.Equal("首期款", saved.Note);
        Assert.Equal(new DateTime(2026, 12, 5), saved.IssueDate);
        Assert.Equal(CompanyInvoiceDirections.Output, saved.Direction);
        Assert.Equal(CompanyInvoiceKinds.Special, saved.Kind);
        Assert.True(saved.Deductible);
        Assert.Null(saved.TransactionId);
        Assert.Null(saved.TransactionInfo);

        // 可选项留空 → null；方向/票种/状态缺省 → 默认值；开票日期缺省 → 今天
        var minimal = await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Number = "N-2",
            CounterpartyName = "客户丙",
            TaxRate = 0.01m,
            AmountExclTax = 50m,
            Direction = "",
            Kind = "",
            Status = "",
            InvoiceCode = "   ",
            CounterpartyTaxNo = " ",
            ItemName = "",
            Note = "  "
        });
        Assert.Equal(CompanyInvoiceDirections.Output, minimal.Direction);
        Assert.Equal(CompanyInvoiceKinds.General, minimal.Kind);
        Assert.Equal(CompanyInvoiceStatuses.Valid, minimal.Status);
        Assert.Equal(DateTime.Today, minimal.IssueDate);
        Assert.Null(minimal.InvoiceCode);
        Assert.Null(minimal.CounterpartyTaxNo);
        Assert.Null(minimal.ItemName);
        Assert.Null(minimal.Note);
        Assert.Equal(0.50m, minimal.TaxAmount);
        Assert.Equal(50.50m, minimal.TotalAmount);
    }

    // ---------------- 唯一号与增删改 ----------------

    [Fact]
    public async Task InvoiceNumber_UniquePerDirectionAndBook_ConflictOnDuplicate()
    {
        await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "DUP-1";
            r.AmountExclTax = 100m;
        }));

        var ex = await Assert.ThrowsAsync<CompanyConflictException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "DUP-1";
            r.AmountExclTax = 200m;
        })));
        Assert.Contains("发票号码已存在", ex.Message);

        // 不同方向可同号
        var otherDirection = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "DUP-1";
            r.Direction = CompanyInvoiceDirections.Input;
            r.AmountExclTax = 200m;
        }));
        Assert.Equal(CompanyInvoiceDirections.Input, otherDirection.Direction);

        // 修改：改成已存在的号 → 冲突；保留自己的号 → 成功；跨方向换号 → 成功
        var second = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "DUP-2";
            r.AmountExclTax = 300m;
        }));
        await Assert.ThrowsAsync<CompanyConflictException>(() => Svc.UpdateInvoiceAsync(second.Id, Req(r =>
        {
            r.Number = "DUP-1";
            r.AmountExclTax = 300m;
        })));

        var renamed = await Svc.UpdateInvoiceAsync(second.Id, Req(r =>
        {
            r.Number = "DUP-2";
            r.AmountExclTax = 350m;
        }));
        Assert.Equal(350m, renamed.AmountExclTax);
        Assert.Equal(45.50m, renamed.TaxAmount);

        // 改成已存在的进项号同样冲突；改成未占用的进项号成功
        await Assert.ThrowsAsync<CompanyConflictException>(() => Svc.UpdateInvoiceAsync(second.Id, Req(r =>
        {
            r.Number = "DUP-1";
            r.Direction = CompanyInvoiceDirections.Input;
            r.AmountExclTax = 350m;
        })));
        var movedDirection = await Svc.UpdateInvoiceAsync(second.Id, Req(r =>
        {
            r.Number = "DUP-3";
            r.Direction = CompanyInvoiceDirections.Input;
            r.AmountExclTax = 350m;
        }));
        Assert.Equal("DUP-3", movedDirection.Number);
        Assert.Equal(CompanyInvoiceDirections.Input, movedDirection.Direction);

        // 其他账套同方向同号允许（唯一索引按账套隔离），且对本账套列表不可见
        using (var db = _host.CreateDb())
        {
            var other = new CompanyBook { Name = "其他账套", IsDefault = false, CompanyName = "" };
            db.CompanyBooks.Add(other);
            db.CompanyInvoices.Add(new CompanyInvoice
            {
                BookId = other.Id,
                Direction = CompanyInvoiceDirections.Output,
                Kind = CompanyInvoiceKinds.General,
                Number = "DUP-1",
                IssueDate = new DateTime(2026, 12, 1),
                CounterpartyName = "别人的客户",
                AmountExclTax = 999m,
                TaxRate = 0.13m,
                TaxAmount = 129.87m,
                TotalAmount = 1128.87m,
                Status = CompanyInvoiceStatuses.Valid
            });
            db.CompanyInvoices.Add(new CompanyInvoice
            {
                BookId = other.Id,
                Direction = CompanyInvoiceDirections.Output,
                Kind = CompanyInvoiceKinds.General,
                Number = "OTHER-9",
                IssueDate = new DateTime(2026, 12, 1),
                CounterpartyName = "别人的客户2",
                AmountExclTax = 10m,
                TaxRate = 0.13m,
                TaxAmount = 1.30m,
                TotalAmount = 11.30m,
                Status = CompanyInvoiceStatuses.Valid
            });
            db.SaveChanges();
        }
        // 其他账套占用的号不挡住本账套
        var own = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "OTHER-9";
            r.AmountExclTax = 400m;
        }));
        Assert.Equal(400m, own.AmountExclTax);
        // 本账套自己的同号仍冲突
        await Assert.ThrowsAsync<CompanyConflictException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "DUP-1";
            r.AmountExclTax = 400m;
        })));

        var listed = await Svc.GetInvoicesAsync();
        Assert.DoesNotContain(listed, i => i.CounterpartyName.StartsWith("别人的客户"));
        Assert.Equal(4, listed.Count);
    }

    [Fact]
    public async Task DeleteInvoice_OnlyUnlinkedAndNotFoundCases()
    {
        var unlinked = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "DEL-1";
            r.AmountExclTax = 100m;
        }));
        await Svc.DeleteInvoiceAsync(unlinked.Id);
        Assert.Empty(await Svc.GetInvoicesAsync());

        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteInvoiceAsync(unlinked.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.UpdateInvoiceAsync(Guid.NewGuid(), Req()));

        var income = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 113m,
            Date = new DateTime(2026, 12, 1),
            Category = "主营业务收入",
            Counterparty = "客户甲"
        });
        var linked = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "DEL-2";
            r.AmountExclTax = 100m;
            r.TransactionId = income.Id;
        }));
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Svc.DeleteInvoiceAsync(linked.Id));
        Assert.Contains("已关联流水", ex.Message);
        Assert.Single(await Svc.GetInvoicesAsync());
    }

    // ---------------- 关联流水 ----------------

    [Fact]
    public async Task InvoiceTransactionLink_EnforcesDirectionAndBook_PopulatesInfo()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户" });
        var cash = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "备用金", Kind = CompanyAccountKinds.Cash });
        var income = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 113m,
            Date = new DateTime(2026, 12, 2),
            Category = "主营业务收入",
            Counterparty = "客户甲",
            AccountId = bank.Id
        });
        var expense = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 113m,
            Date = new DateTime(2026, 12, 3),
            Category = "云服务与软件",
            Counterparty = "云厂商",
            AccountId = bank.Id
        });
        var transfer = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Transfer,
            Amount = 50m,
            Date = new DateTime(2026, 12, 4),
            AccountId = bank.Id,
            ToAccountId = cash.Id
        });

        // 输出发票挂收入流水，带 TransactionInfo
        var output = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-1";
            r.AmountExclTax = 100m;
            r.TransactionId = income.Id;
        }));
        Assert.Equal(income.Id, output.TransactionId);
        Assert.Equal("2026-12-02 · 主营业务收入 · 客户甲", output.TransactionInfo);

        // 一条流水可以挂多张票
        var second = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-2";
            r.AmountExclTax = 50m;
            r.TransactionId = income.Id;
        }));
        Assert.Equal(income.Id, second.TransactionId);

        // 进项发票挂支出流水
        var input = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-3";
            r.Direction = CompanyInvoiceDirections.Input;
            r.AmountExclTax = 100m;
            r.TransactionId = expense.Id;
        }));
        Assert.Equal("2026-12-03 · 云服务与软件 · 云厂商", input.TransactionInfo);

        // 方向不符
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-4";
            r.TransactionId = expense.Id;
        })));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-5";
            r.Direction = CompanyInvoiceDirections.Input;
            r.TransactionId = income.Id;
        })));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-6";
            r.TransactionId = transfer.Id;
        })));

        // 流水不存在 / 属于其他账套
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-7";
            r.TransactionId = Guid.NewGuid();
        })));
        Guid otherBookTxId;
        using (var db = _host.CreateDb())
        {
            var other = new CompanyBook { Name = "别人账套", IsDefault = false, CompanyName = "" };
            db.CompanyBooks.Add(other);
            var otherTx = new CompanyTransaction
            {
                BookId = other.Id,
                Type = CompanyTransactionTypes.Income,
                Amount = 113m,
                Date = new DateTime(2026, 12, 1),
                Category = "主营业务收入"
            };
            db.CompanyTransactions.Add(otherTx);
            db.SaveChanges();
            otherBookTxId = otherTx.Id;
        }
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-8";
            r.TransactionId = otherBookTxId;
        })));

        // 修改：换关联 / 解除关联 / 改方向但保留不匹配的关联
        var updated = await Svc.UpdateInvoiceAsync(output.Id, Req(r =>
        {
            r.Number = "L-1";
            r.AmountExclTax = 100m;
            r.TransactionId = null;
        }));
        Assert.Null(updated.TransactionId);
        Assert.Null(updated.TransactionInfo);

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateInvoiceAsync(second.Id, Req(r =>
        {
            r.Number = "L-2";
            r.Direction = CompanyInvoiceDirections.Input;
            r.AmountExclTax = 50m;
            r.TransactionId = income.Id;
        })));

        // 删除流水：发票保留并解除关联
        await Svc.DeleteTransactionAsync(income.Id);
        var afterTxDelete = (await Svc.GetInvoicesAsync()).Single(i => i.Id == second.Id);
        Assert.Null(afterTxDelete.TransactionId);
        Assert.Null(afterTxDelete.TransactionInfo);

        // 无对方名称的流水：TransactionInfo 只有日期 · 分类
        var bareIncome = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 10m,
            Date = new DateTime(2026, 12, 8),
            Category = "利息收入"
        });
        var bareInvoice = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "L-9";
            r.AmountExclTax = 9.90m;
            r.TransactionId = bareIncome.Id;
        }));
        Assert.Equal("2026-12-08 · 利息收入", bareInvoice.TransactionInfo);
    }

    // ---------------- 作废 / 恢复 与待办联动 ----------------

    [Fact]
    public async Task InvoiceValidity_DrivesPendingInvoicesAndHasLinkedInvoice()
    {
        var income = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 113m,
            Date = new DateTime(2026, 12, 1),
            Category = "主营业务收入",
            RequiresInvoice = true
        });
        var expense = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 106m,
            Date = new DateTime(2026, 12, 2),
            Category = "云服务与软件",
            RequiresInvoice = true
        });

        var pending = await Svc.GetPendingInvoicesAsync();
        Assert.Single(pending.UninvoicedIncomes);
        Assert.Single(pending.MissingExpenseInvoices);

        // 先作废的票挂上：待办仍在
        var outInv = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "V-1";
            r.AmountExclTax = 100m;
            r.TransactionId = income.Id;
            r.Status = CompanyInvoiceStatuses.Void;
        }));
        Assert.Equal(CompanyInvoiceStatuses.Void, outInv.Status);
        pending = await Svc.GetPendingInvoicesAsync();
        Assert.Single(pending.UninvoicedIncomes);
        Assert.False((await Svc.GetTransactionsAsync()).Single(t => t.Id == income.Id).HasLinkedInvoice);

        // 恢复有效：待办消失
        outInv = await Svc.UpdateInvoiceAsync(outInv.Id, Req(r =>
        {
            r.Number = "V-1";
            r.AmountExclTax = 100m;
            r.TransactionId = income.Id;
            r.Status = CompanyInvoiceStatuses.Valid;
        }));
        Assert.Equal(CompanyInvoiceStatuses.Valid, outInv.Status);
        pending = await Svc.GetPendingInvoicesAsync();
        Assert.Empty(pending.UninvoicedIncomes);
        Assert.True((await Svc.GetTransactionsAsync()).Single(t => t.Id == income.Id).HasLinkedInvoice);

        // 作废：回到待办
        var voided = await Svc.UpdateInvoiceAsync(outInv.Id, Req(r =>
        {
            r.Number = "V-1";
            r.AmountExclTax = 100m;
            r.TransactionId = income.Id;
            r.Status = CompanyInvoiceStatuses.Void;
        }));
        Assert.Equal(CompanyInvoiceStatuses.Void, voided.Status);
        pending = await Svc.GetPendingInvoicesAsync();
        Assert.Single(pending.UninvoicedIncomes);
        Assert.Equal(113m, pending.UninvoicedIncomeAmount);
        Assert.False((await Svc.GetTransactionsAsync()).Single(t => t.Id == income.Id).HasLinkedInvoice);

        // 进项票：有效清缺票，作废恢复待办
        var inInv = await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "V-2";
            r.Direction = CompanyInvoiceDirections.Input;
            r.AmountExclTax = 100m;
            r.TaxRate = 0.06m;
            r.TransactionId = expense.Id;
        }));
        pending = await Svc.GetPendingInvoicesAsync();
        Assert.Empty(pending.MissingExpenseInvoices);
        Assert.Equal(0m, pending.MissingExpenseInvoiceAmount);

        await Svc.UpdateInvoiceAsync(inInv.Id, Req(r =>
        {
            r.Number = "V-2";
            r.Direction = CompanyInvoiceDirections.Input;
            r.AmountExclTax = 100m;
            r.TaxRate = 0.06m;
            r.TransactionId = expense.Id;
            r.Status = CompanyInvoiceStatuses.Void;
        }));
        pending = await Svc.GetPendingInvoicesAsync();
        Assert.Single(pending.MissingExpenseInvoices);
        Assert.Equal(106m, pending.MissingExpenseInvoiceAmount);
        Assert.False((await Svc.GetTransactionsAsync()).Single(t => t.Id == expense.Id).HasLinkedInvoice);

        // 汇总里的待票计数同步
        var summary = await Svc.GetSummaryAsync(2026, 12);
        Assert.Equal(1, summary.PendingInvoices.UninvoicedIncomeCount);
        Assert.Equal(1, summary.PendingInvoices.MissingExpenseInvoiceCount);
    }

    // ---------------- 列表筛选 ----------------

    [Fact]
    public async Task GetInvoices_FiltersByPeriodDirectionStatusAndKeyword()
    {
        await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "F-2025";
            r.IssueDate = new DateTime(2025, 12, 31);
            r.CounterpartyName = "去年客户";
            r.AmountExclTax = 100m;
        }));
        await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "F-JAN";
            r.Direction = CompanyInvoiceDirections.Input;
            r.IssueDate = new DateTime(2026, 1, 10);
            r.CounterpartyName = "一月供应商";
            r.ItemName = "云主机";
            r.AmountExclTax = 100m;
        }));
        await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "F-MAR";
            r.IssueDate = new DateTime(2026, 3, 31);
            r.Status = CompanyInvoiceStatuses.Void;
            r.CounterpartyName = "作废客户";
            r.Note = "开错了";
            r.AmountExclTax = 100m;
        }));
        await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "F-APR";
            r.IssueDate = new DateTime(2026, 4, 1);
            r.CounterpartyName = "四月客户";
            r.AmountExclTax = 100m;
        }));
        await Svc.CreateInvoiceAsync(Req(r =>
        {
            r.Number = "F-DEC";
            r.Direction = CompanyInvoiceDirections.Input;
            r.IssueDate = new DateTime(2026, 12, 15);
            r.CounterpartyName = "年末供应商";
            r.AmountExclTax = 100m;
        }));

        Assert.Equal(
            ["F-DEC", "F-APR", "F-MAR", "F-JAN", "F-2025"],
            (await Svc.GetInvoicesAsync()).Select(i => i.Number));

        Assert.Equal(
            ["F-DEC", "F-APR", "F-MAR", "F-JAN"],
            (await Svc.GetInvoicesAsync(year: 2026)).Select(i => i.Number));
        Assert.Equal(
            ["F-MAR", "F-JAN"],
            (await Svc.GetInvoicesAsync(2026, quarter: 1)).Select(i => i.Number));
        Assert.Equal(
            ["F-APR"],
            (await Svc.GetInvoicesAsync(2026, quarter: 2)).Select(i => i.Number));
        Assert.Equal(
            ["F-DEC"],
            (await Svc.GetInvoicesAsync(2026, quarter: 4)).Select(i => i.Number));
        Assert.Equal(
            ["F-2025"],
            (await Svc.GetInvoicesAsync(year: 2025)).Select(i => i.Number));

        Assert.Equal(
            ["F-DEC", "F-JAN"],
            (await Svc.GetInvoicesAsync(direction: CompanyInvoiceDirections.Input)).Select(i => i.Number));
        Assert.Equal(
            ["F-MAR"],
            (await Svc.GetInvoicesAsync(status: CompanyInvoiceStatuses.Void)).Select(i => i.Number));
        Assert.Equal(
            ["F-DEC", "F-APR", "F-JAN", "F-2025"],
            (await Svc.GetInvoicesAsync(status: CompanyInvoiceStatuses.Valid)).Select(i => i.Number));

        Assert.Equal(["F-JAN"], (await Svc.GetInvoicesAsync(keyword: "云主机")).Select(i => i.Number));
        Assert.Equal(["F-APR"], (await Svc.GetInvoicesAsync(keyword: "四月")).Select(i => i.Number));
        Assert.Equal(["F-MAR"], (await Svc.GetInvoicesAsync(keyword: "开错")).Select(i => i.Number));
        Assert.Equal(["F-2025"], (await Svc.GetInvoicesAsync(keyword: "2025")).Select(i => i.Number));

        Assert.Equal(
            ["F-JAN"],
            (await Svc.GetInvoicesAsync(2026, quarter: 1, direction: CompanyInvoiceDirections.Input, status: CompanyInvoiceStatuses.Valid, keyword: "供应商")).Select(i => i.Number));

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetInvoicesAsync(2026, quarter: 0));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetInvoicesAsync(2026, quarter: 5));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetInvoicesAsync(year: 1999));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetInvoicesAsync(year: 2101));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetInvoicesAsync(direction: "out"));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetInvoicesAsync(status: "cancel"));
    }

    // ---------------- 辅助 ----------------

    private static CompanyInvoiceRequest Req(Action<CompanyInvoiceRequest>? mutate = null)
    {
        var req = new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            Kind = CompanyInvoiceKinds.General,
            Number = "INV-001",
            IssueDate = new DateTime(2026, 12, 1),
            CounterpartyName = "客户甲",
            TaxRate = 0.13m,
            AmountExclTax = 100m
        };
        mutate?.Invoke(req);
        return req;
    }
}
