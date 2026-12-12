using BrokerDesk.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BrokerDesk.Infrastructure;

/// <summary>
/// Development demo seed. Runs only when Seed:DemoData is true (never in production by default).
/// All carriers, customers and rates are fictional and clearly marked as demo data.
/// Passwords are development-only defaults documented in the README; change them via configuration.
/// </summary>
public static class SeedData
{
    public const string DemoTenantSlug = "demo-agency";
    public const string SecondTenantSlug = "second-agency";

    public sealed class DemoPasswords
    {
        public string PlatformAdmin { get; set; } = "Admin123!";
        public string Owner { get; set; } = "Owner123!";
        public string Agent { get; set; } = "Agent123!";
        public string Finance { get; set; } = "Finance123!";
        public string Claims { get; set; } = "Claims123!";
        public string Operations { get; set; } = "Ops123!!";
        public string Customer { get; set; } = "Customer123!";
    }

    public static async Task SeedAsync(AppDbContext db, UserManager<ApplicationUser> users, RoleManager<IdentityRole<Guid>> roles, DemoPasswords passwords, ILogger logger, CancellationToken ct = default)
    {
        foreach (var role in RoleNames.All)
            if (!await roles.RoleExistsAsync(role))
                await roles.CreateAsync(new IdentityRole<Guid> { Name = role });

        var platformAdmin = await EnsureUserAsync(users, "admin@brokerdesk.local", "Platform Administrator", passwords.PlatformAdmin, null, null, RoleNames.PlatformAdministrator);
        if (platformAdmin is null) { logger.LogWarning("Could not create platform admin seed user."); return; }

        if (await db.Tenants.AnyAsync(t => t.Slug == DemoTenantSlug, ct)) return;

        var tenant = new Tenant
        {
            Name = "Demo Insurance Agency (Demo)", Slug = DemoTenantSlug, CurrencyCode = "BDT",
            TimeZoneId = "Asia/Dhaka", DefaultTaxRatePercent = 0m, RenewalReminderDays = "30,15,7,0",
            ContactEmail = "hello@demo-agency.local", ContactPhone = "+880-2-0000000",
            Address = "Level 8, Demo Tower, Gulshan, Dhaka (fictional demo address)"
        };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);
        var tid = tenant.Id;

        var owner = await EnsureUserAsync(users, "owner@demo.local", "Demo Agency Owner", passwords.Owner, tid, null, RoleNames.AgencyOwner);
        var agent = await EnsureUserAsync(users, "agent@demo.local", "Arif Hossain (Agent)", passwords.Agent, tid, null, RoleNames.Agent);
        var finance = await EnsureUserAsync(users, "finance@demo.local", "Nusrat Finance (Demo)", passwords.Finance, tid, null, RoleNames.FinanceOfficer);
        var claimsOfficer = await EnsureUserAsync(users, "claims@demo.local", "Sharmin Claims (Demo)", passwords.Claims, tid, null, RoleNames.ClaimsOfficer);
        var ops = await EnsureUserAsync(users, "ops@demo.local", "Rafi Operations (Demo)", passwords.Operations, tid, null, RoleNames.OperationsOfficer);

        var now = DateTime.UtcNow;

        var carriers = new[]
        {
            new InsuranceCarrier { TenantId = tid, Name = "Padma General Insurance (Demo)", Code = "PADMA", Email = "agency@padma-demo.local", Phone = "+880-2-1111111", Website = "https://example.invalid/padma-demo", Status = CarrierStatus.Active, SupportedBusinessLines = "Motor, Property, SME", Notes = "Fictional demo carrier. No real integration.", IsDemoData = true },
            new InsuranceCarrier { TenantId = tid, Name = "Jamuna Mutual Insurance (Demo)", Code = "JAMUNA", Email = "agency@jamuna-demo.local", Phone = "+880-2-2222222", Status = CarrierStatus.Active, SupportedBusinessLines = "Motor, Travel, Health", Notes = "Fictional demo carrier.", IsDemoData = true },
            new InsuranceCarrier { TenantId = tid, Name = "BayView Assurance (Demo)", Code = "BAYVIEW", Email = "agency@bayview-demo.local", Phone = "+880-2-3333333", Status = CarrierStatus.Active, SupportedBusinessLines = "Property, SME, Travel", Notes = "Fictional demo carrier.", IsDemoData = true },
            new InsuranceCarrier { TenantId = tid, Name = "Hillcrest General (Demo)", Code = "HILLCREST", Email = "agency@hillcrest-demo.local", Phone = "+880-2-4444444", Status = CarrierStatus.Onboarding, SupportedBusinessLines = "Motor, SME", Notes = "Fictional demo carrier, onboarding.", IsDemoData = true }
        };
        db.Carriers.AddRange(carriers);

        var products = new List<InsuranceProduct>();
        void AddProduct(Guid carrierId, string name, BusinessLine line, decimal sum, decimal flat, decimal rate, decimal deductiblePct, decimal fee, decimal commissionPct, string coverage)
        {
            var p = new InsuranceProduct
            {
                TenantId = tid, CarrierId = carrierId, Name = name, BusinessLine = line, IsDemoData = true, IsActive = true,
                Description = $"{name} — illustrative demo product.", CoverageSummary = coverage,
                Exclusions = "War, racing, deliberate damage and other policy exclusions apply (illustrative).",
                EligibilityNotes = "Subject to carrier underwriting. Demo rates only.",
                DefaultSumInsured = sum, MinSumInsured = sum / 2, MaxSumInsured = sum * 5,
                BasePremiumFlat = flat, RatePerThousandOfSumInsured = rate, DeductiblePercent = deductiblePct,
                PolicyFee = fee, DefaultCommissionPercent = commissionPct
            };
            products.Add(p); db.Products.Add(p);
        }
        AddProduct(carriers[0].Id, "Motor Comprehensive (Demo)", BusinessLine.Motor, 1800000m, 8500m, 14m, 1m, 500m, 15m, "Own damage + third-party liability, windscreen add-on available.");
        AddProduct(carriers[0].Id, "Home Property Shield (Demo)", BusinessLine.Property, 5000000m, 6500m, 1.8m, 0.5m, 300m, 12m, "Fire, flood and burglary cover for a residence.");
        AddProduct(carriers[1].Id, "Motor Third-Party (Demo)", BusinessLine.Motor, 1000000m, 4200m, 6m, 2m, 250m, 10m, "Compulsory third-party liability only.");
        AddProduct(carriers[1].Id, "Travel Safe Standard (Demo)", BusinessLine.Travel, 500000m, 2800m, 4m, 0m, 150m, 18m, "Emergency medical, trip cancellation and baggage delay.");
        AddProduct(carriers[2].Id, "SME Business Pack (Demo)", BusinessLine.Sme, 10000000m, 18000m, 2.2m, 1m, 1000m, 14m, "Property, liability and business interruption starter pack for small businesses.");
        AddProduct(carriers[2].Id, "Home Contents Plus (Demo)", BusinessLine.Property, 2500000m, 3800m, 2m, 0.5m, 200m, 12m, "Household contents against fire and burglary.");
        AddProduct(carriers[1].Id, "Family Health Care (Demo)", BusinessLine.Health, 1000000m, 9800m, 9m, 5m, 400m, 16m, "Hospitalisation cover for a family floater (illustrative).");
        AddProduct(carriers[3].Id, "Commercial Fleet Cover (Demo)", BusinessLine.Motor, 8000000m, 32000m, 11m, 1.5m, 1500m, 15m, "Fleet motor cover for a small transport business.");
        await db.SaveChangesAsync(ct);

        foreach (var c in carriers)
            db.CommissionAgreements.Add(new CommissionAgreement { TenantId = tid, CarrierId = c.Id, Type = CommissionType.Percentage, Percent = c.Code == "PADMA" ? 15m : c.Code == "JAMUNA" ? 12m : 14m, CurrencyCode = "BDT", IsActive = true, EffectiveFromUtc = now.AddYears(-1) });
        await db.SaveChangesAsync(ct);

        Customer MkCustomer(string first, string last, string? company, string email, string? phone, CustomerStatus status, string? occupation, Guid? agentId)
        {
            var cust = new Customer
            {
                TenantId = tid, Type = company is null ? CustomerType.Individual : CustomerType.Business,
                FirstName = first, LastName = last, CompanyName = company, Email = email, Phone = phone, Mobile = phone,
                Address = "Dhaka, Bangladesh (demo)", City = "Dhaka", Status = status, Occupation = occupation,
                AssignedAgentUserId = agentId, Source = "Referral (demo)", NationalId = "DEMO-" + email[..3].ToUpperInvariant()
            };
            db.Customers.Add(cust);
            return cust;
        }

        var c1 = MkCustomer("Tanvir", "Rahman", null, "tanvir.rahman@demo.local", "+8801700000001", CustomerStatus.Active, "Banker", agent?.Id);
        var c2 = MkCustomer("Fatema", "Akter", null, "fatema.akter@demo.local", "+8801700000002", CustomerStatus.Active, "Teacher", agent?.Id);
        var c3 = MkCustomer("Karim", "Traders", "Karim Traders Ltd", "info@karimtraders.demo.local", "+8801700000003", CustomerStatus.Active, "Retail business", agent?.Id);
        var c4 = MkCustomer("Shakil", "Khan", null, "shakil.khan@demo.local", "+8801700000004", CustomerStatus.Lead, "Engineer", agent?.Id);
        var c5 = MkCustomer("Mitu", "Das", null, "mitu.das@demo.local", "+8801700000005", CustomerStatus.Active, "Doctor", agent?.Id);
        var c6 = MkCustomer("Green", "Mart", "Green Mart Retail", "hello@greenmart.demo.local", "+8801700000006", CustomerStatus.Active, "Supermarket", agent?.Id);
        var c7 = MkCustomer("Rina", "Begum", null, "rina.begum@demo.local", "+8801700000007", CustomerStatus.Lead, "Homemaker", agent?.Id);
        var c8 = MkCustomer("Imran", "Hossain", null, "imran.hossain@demo.local", "+8801700000008", CustomerStatus.Inactive, "Driver", agent?.Id);
        await db.SaveChangesAsync(ct);

        // Customer portal account linked to the first demo customer.
        await EnsureUserAsync(users, "customer@demo.local", "Tanvir Rahman", passwords.Customer, tid, c1.Id, RoleNames.Customer);
        if (agent is not null)
        {
            db.CustomerNotes.Add(new CustomerNote { TenantId = tid, CustomerId = c1.Id, AuthorUserId = agent.Id, Body = "Prefers renewal reminders by email two weeks before expiry. Family motor policy." });
            db.CustomerActivities.Add(new CustomerActivity { TenantId = tid, CustomerId = c1.Id, Type = "Call", Description = "Discussed renewal and windscreen add-on.", CreatedByUserId = agent.Id });
            await db.SaveChangesAsync(ct);
        }

        Policy MkPolicy(Customer cust, InsuranceProduct product, InsuranceCarrier carrier, decimal sumInsured, DateTime start, DateTime end, PolicyStatus status, string carrierNo, int seq)
        {
            var input = new PremiumInput(sumInsured, product.BasePremiumFlat, product.RatePerThousandOfSumInsured, 0m, product.PolicyFee, 0m, product.DeductiblePercent);
            var b = PremiumCalculator.Calculate(input, "BDT");
            var policy = new Policy
            {
                TenantId = tid, Number = $"PO-{seq:D5}", CarrierPolicyNumber = carrierNo,
                CustomerId = cust.Id, CarrierId = carrier.Id, ProductId = product.Id, AgentUserId = agent?.Id,
                Status = status, SumInsured = sumInsured, Premium = b.TotalPremium, CommissionablePremium = b.CommissionablePremium,
                CurrencyCode = "BDT", DeductibleAmount = b.DeductibleAmount, CoverageSummary = product.CoverageSummary,
                StartDateUtc = start, EndDateUtc = end, RenewalDateUtc = end,
                History = new List<PolicyHistory> { new() { TenantId = tid, Action = "Issued", Description = "Issued after carrier approval (demo seed)." } }
            };
            db.Policies.Add(policy);
            return policy;
        }

        var p1 = MkPolicy(c1, products[0], carriers[0], 1800000m, now.AddMonths(-11).AddDays(20), now.AddDays(12), PolicyStatus.Active, "PAD-MA-1001", 1);
        var p2 = MkPolicy(c3, products[4], carriers[2], 10000000m, now.AddMonths(-11).AddDays(28), now.AddDays(5), PolicyStatus.Active, "BAY-SME-2001", 2);
        var p3 = MkPolicy(c2, products[1], carriers[0], 5000000m, now.AddMonths(-6), now.AddDays(180), PolicyStatus.Active, "PAD-HOME-3001", 3);
        var p4 = MkPolicy(c5, products[6], carriers[1], 1000000m, now.AddMonths(-5), now.AddDays(25), PolicyStatus.Active, "JAM-HLT-4001", 4);
        var p5 = MkPolicy(c6, products[5], carriers[2], 2500000m, now.AddMonths(-2), now.AddDays(300), PolicyStatus.Active, "BAY-HOME-5001", 5);
        var p6 = MkPolicy(c1, products[3], carriers[1], 500000m, now.AddMonths(-13), now.AddDays(-20), PolicyStatus.Expired, "JAM-TRV-6001", 6);
        var p7 = MkPolicy(c4, products[2], carriers[1], 1000000m, now.AddDays(-3), now.AddDays(362), PolicyStatus.Active, "JAM-MOT-7001", 7);
        var p8 = MkPolicy(c8, products[0], carriers[0], 1200000m, now.AddMonths(-14), now.AddDays(-40), PolicyStatus.Lapsed, "PAD-MA-8001", 8);
        await db.SaveChangesAsync(ct);

        // Payments + ledger + commissions for full/partial payments.
        var paymentSeq = 0;
        async Task<Payment> AddPayment(Customer cust, Policy policy, decimal amount, int daysAgo, string reference, bool recognizeCommission)
        {
            paymentSeq++;
            var payment = new Payment
            {
                TenantId = tid, ReceiptNumber = $"RC-{paymentSeq:D5}",
                CustomerId = cust.Id, PolicyId = policy.Id, Amount = amount, CurrencyCode = "BDT",
                Method = PaymentMethod.BankTransfer, Reference = reference,
                PaymentDateUtc = now.AddDays(-daysAgo), Status = PaymentStatus.Recorded,
                RecordedByUserId = finance?.Id, IdempotencyKey = $"SEED-{reference}"
            };
            db.Payments.Add(payment);
            db.LedgerEntries.Add(new FinancialLedgerEntry { TenantId = tid, Type = LedgerEntryType.PremiumReceipt, Amount = amount, CurrencyCode = "BDT", ReferenceType = nameof(Payment), ReferenceId = payment.Id, Description = $"Premium receipt {payment.ReceiptNumber}" });
            await db.SaveChangesAsync(ct);
            if (recognizeCommission)
            {
                var agreement = await db.CommissionAgreements.FirstOrDefaultAsync(a => a.CarrierId == policy.CarrierId, ct);
                var percent = agreement?.Percent ?? 15m;
                var paidRatio = policy.Premium == 0 ? 1m : Math.Min(1m, amount / policy.Premium);
                var comm = MoneyRules.Round(policy.CommissionablePremium * percent / 100m * paidRatio);
                if (comm > 0 && !await db.CommissionEntries.AnyAsync(c => c.IdempotencyKey == $"COMM-PAY-{payment.Id:N}", ct))
                {
                    var entry = new CommissionEntry
                    {
                        TenantId = tid, PolicyId = policy.Id, PaymentId = payment.Id, CarrierId = policy.CarrierId,
                        AgentUserId = policy.AgentUserId, Type = CommissionType.Percentage, RatePercent = percent,
                        CommissionablePremium = policy.CommissionablePremium, Amount = comm, CurrencyCode = "BDT",
                        Status = CommissionStatus.Recognized, IdempotencyKey = $"COMM-PAY-{payment.Id:N}", RecognizedAtUtc = now.AddDays(-daysAgo)
                    };
                    db.CommissionEntries.Add(entry);
                    db.LedgerEntries.Add(new FinancialLedgerEntry { TenantId = tid, Type = LedgerEntryType.CommissionEarned, Amount = comm, CurrencyCode = "BDT", ReferenceType = nameof(CommissionEntry), ReferenceId = entry.Id, Description = $"Commission recognised ({percent}%) for {payment.ReceiptNumber}" });
                    await db.SaveChangesAsync(ct);
                }
            }
            return payment;
        }

        await AddPayment(c1, p1, p1.Premium, 340, "DEMO-BANK-001", true);
        await AddPayment(c3, p2, p2.Premium, 330, "DEMO-BANK-002", true);
        await AddPayment(c2, p3, MoneyRules.Round(p3.Premium / 2), 100, "DEMO-BANK-003", true);
        await AddPayment(c5, p4, p4.Premium, 140, "DEMO-BANK-004", true);
        await AddPayment(c4, p7, p7.Premium, 3, "DEMO-BANK-005", true);
        await AddPayment(c6, p5, MoneyRules.Round(p5.Premium * 0.6m), 30, "DEMO-BANK-006", false);

        // One carrier commission payment settling two entries.
        var padmaEntries = await db.CommissionEntries.Where(c => c.CarrierId == carriers[0].Id && c.Status == CommissionStatus.Recognized).OrderBy(c => c.CreatedAtUtc).Take(1).ToListAsync(ct);
        if (padmaEntries.Any())
        {
            var total = padmaEntries.Sum(e => e.Amount);
            var cp = new CommissionPayment { TenantId = tid, CarrierId = carriers[0].Id, Amount = total, CurrencyCode = "BDT", PaymentDateUtc = now.AddDays(-20), Reference = "DEMO-COMM-001", RecordedByUserId = finance?.Id };
            db.CommissionPayments.Add(cp);
            db.LedgerEntries.Add(new FinancialLedgerEntry { TenantId = tid, Type = LedgerEntryType.CommissionPaid, Amount = total, CurrencyCode = "BDT", ReferenceType = nameof(CommissionPayment), ReferenceId = cp.Id, Description = "Commission received from Padma General (Demo)" });
            foreach (var e in padmaEntries)
            {
                e.Status = CommissionStatus.Paid; e.PaidAtUtc = now.AddDays(-20);
                db.CommissionPaymentAllocations.Add(new CommissionPaymentAllocation { TenantId = tid, CommissionPaymentId = cp.Id, CommissionEntryId = e.Id, Amount = e.Amount, CurrencyCode = "BDT", CreatedAtUtc = now.AddDays(-20) });
            }
            await db.SaveChangesAsync(ct);
        }

        // Quotations across the pipeline.
        Quotation MkQuote(Customer cust, InsuranceProduct product, QuotationStatus status, decimal sum, int seq, string risk)
        {
            var q = new Quotation
            {
                TenantId = tid, Number = $"QT-{seq:D5}", CustomerId = cust.Id, ProductId = product.Id,
                BusinessLine = product.BusinessLine, Status = status, SumInsured = sum, CurrencyCode = "BDT",
                RiskSummary = risk, DesiredStartDateUtc = now.AddDays(7), ExpiresAtUtc = now.AddDays(10),
                AssignedAgentUserId = agent?.Id
            };
            db.Quotations.Add(q);
            return q;
        }
        QuotationOption MkCalcOption(Quotation q, InsuranceCarrier carrier, InsuranceProduct product, decimal addOn = 0m)
        {
            var b = PremiumCalculator.Calculate(new PremiumInput(q.SumInsured, product.BasePremiumFlat, product.RatePerThousandOfSumInsured, addOn, product.PolicyFee, 0m, product.DeductiblePercent), "BDT");
            var o = new QuotationOption
            {
                TenantId = tid, QuotationId = q.Id, CarrierId = carrier.Id, BasePremium = b.BasePremium, AddOnPremium = addOn,
                PolicyFee = b.PolicyFee, TaxAmount = 0m, TotalPremium = b.TotalPremium, CommissionablePremium = b.CommissionablePremium,
                CoverageLimit = q.SumInsured, DeductibleAmount = b.DeductibleAmount, CurrencyCode = "BDT",
                CoverageNotes = "Illustrative demo calculation. Not an insurer-approved price.", ValidUntilUtc = now.AddDays(10)
            };
            db.QuotationOptions.Add(o);
            return o;
        }

        var q1 = MkQuote(c4, products[0], QuotationStatus.Presented, 1500000m, 1, "Toyota Corolla 2019, private use, Dhaka. Driver age 29, no claims in 3 years.");
        MkCalcOption(q1, carriers[0], products[0]);
        MkCalcOption(q1, carriers[1], products[2]);
        var q2 = MkQuote(c7, products[3], QuotationStatus.Accepted, 500000m, 2, "Europe trip, 12 days, couple travelling.");
        var q2o = MkCalcOption(q2, carriers[1], products[3]);
        q2.SelectedOptionId = q2o.Id; q2o.IsSelected = true; q2.AcceptedAtUtc = now.AddDays(-1);
        var q3 = MkQuote(c2, products[1], QuotationStatus.Draft, 4000000m, 3, "3-bed flat, Uttara. RCC building.");
        var q4 = MkQuote(c5, products[0], QuotationStatus.Converted, 2000000m, 4, "Honda City 2021, private use.");
        var q4o = MkCalcOption(q4, carriers[0], products[0], 2500m);
        q4.SelectedOptionId = q4o.Id; q4o.IsSelected = true;
        await db.SaveChangesAsync(ct);

        var proposal = new Proposal
        {
            TenantId = tid, Number = "PR-00001", QuotationId = q4.Id, QuotationOptionId = q4o.Id,
            CustomerId = c5.Id, CarrierId = carriers[0].Id, ProductId = products[0].Id,
            Status = ProposalStatus.Approved, CarrierReference = "PADMA-PROP-9001",
            DocumentChecklist = "Driving licence copy; NID copy; vehicle registration (demo checklist).",
            UnderwritingNotes = "Carrier approved standard terms (demo record).",
            SubmittedAtUtc = now.AddDays(-4), ReviewedAtUtc = now.AddDays(-3), PreparedByUserId = agent?.Id,
            History = new List<ProposalHistory>
            {
                new() { TenantId = tid, Status = ProposalStatus.Draft, Note = "Prepared from accepted quotation." },
                new() { TenantId = tid, Status = ProposalStatus.Submitted, Note = "Submitted to carrier." },
                new() { TenantId = tid, Status = ProposalStatus.Approved, Note = "Carrier approved (demo)." }
            }
        };
        db.Proposals.Add(proposal);

        // Claims in different stages.
        var claimSeq = 0;
        Claim MkClaim(Policy policy, Customer cust, ClaimStatus status, decimal estimate, string desc, int daysAgo)
        {
            claimSeq++;
            var claim = new Claim
            {
                TenantId = tid, Number = $"CL-{claimSeq:D5}",
                PolicyId = policy.Id, CustomerId = cust.Id, IncidentDateUtc = now.AddDays(-daysAgo - 2),
                ReportedDateUtc = now.AddDays(-daysAgo), Description = desc, EstimatedAmount = estimate, CurrencyCode = "BDT",
                Status = status, AssignedOfficerUserId = claimsOfficer?.Id,
                History = new List<ClaimHistory> { new() { TenantId = tid, Status = ClaimStatus.Reported, Note = "FNOL recorded (demo)." } }
            };
            db.Claims.Add(claim);
            return claim;
        }
        var cl1 = MkClaim(p1, c1, ClaimStatus.UnderReview, 85000m, "Rear-end collision on Airport Road; bumper and boot damage. Police report attached (demo).", 6);
        cl1.InsurerReference = "PAD-MA-CL-101";
        var cl2 = MkClaim(p3, c2, ClaimStatus.Reported, 42000m, "Kitchen fire damage reported by policyholder (demo).", 1);
        var cl3 = MkClaim(p2, c3, ClaimStatus.Settled, 150000m, "Stock damage after water ingress at retail premises (demo).", 60);
        cl3.ApprovedAmount = 140000m; cl3.PaidAmount = 140000m; cl3.InsurerReference = "BAY-SME-CL-201";
        cl3.History.Add(new ClaimHistory { TenantId = tid, ClaimId = cl3.Id, Status = ClaimStatus.Settled, Note = "Carrier settled BDT 140,000 (demo record)." });
        await db.SaveChangesAsync(ct);

        // Renewal queue records (job scan is also idempotent against these cycle keys).
        foreach (var (pol, cust) in new[] { (p1, c1), (p2, c3), (p4, c5) })
        {
            db.PolicyRenewals.Add(new PolicyRenewal
            {
                TenantId = tid, PolicyId = pol.Id, CustomerId = cust.Id, AssignedAgentUserId = agent?.Id,
                Status = RenewalStatus.Pending, DueDateUtc = pol.EndDateUtc,
                CycleKey = WorkflowRules.RenewalCycleKey(pol.Id, pol.EndDateUtc)
            });
        }
        db.Notifications.Add(new Notification
        {
            TenantId = tid, CustomerId = c1.Id, Channel = "Email", RecipientEmail = c1.Email,
            Subject = "Welcome to BrokerDesk (Demo)", Body = "This is a demo notification queued by the seed data. It will be dispatched to the local Mailpit inbox.",
            Status = NotificationStatus.Queued, IdempotencyKey = "SEED-WELCOME-C1", RelatedEntityType = nameof(Customer), RelatedEntityId = c1.Id
        });
        db.AuditLogs.Add(new AuditLog { TenantId = tid, ActorName = "system-seed", Action = "Seed.DemoData", EntityType = "Tenant", EntityId = tid.ToString(), Description = "Development demo data seeded." });
        await db.SaveChangesAsync(ct);

        // Second tenant so isolation can be demonstrated and tested manually.
        var tenant2 = new Tenant { Name = "Second Demo Agency", Slug = SecondTenantSlug, CurrencyCode = "BDT", TimeZoneId = "Asia/Dhaka", DefaultTaxRatePercent = 0m, ContactEmail = "hello@second.local" };
        db.Tenants.Add(tenant2);
        await db.SaveChangesAsync(ct);
        var owner2 = await EnsureUserAsync(users, "owner@second.local", "Second Agency Owner", passwords.Owner, tenant2.Id, null, RoleNames.AgencyOwner);
        if (owner2 is not null)
        {
            db.Customers.Add(new Customer { TenantId = tenant2.Id, Type = CustomerType.Individual, FirstName = "Second", LastName = "TenantCustomer", Email = "second.customer@demo.local", Status = CustomerStatus.Active });
            await db.SaveChangesAsync(ct);
        }

        logger.LogInformation("Demo seed complete for tenant {Slug}", DemoTenantSlug);
    }

    private static async Task<ApplicationUser?> EnsureUserAsync(UserManager<ApplicationUser> users, string email, string fullName, string password, Guid? tenantId, Guid? customerId, string role)
    {
        var existing = await users.FindByEmailAsync(email);
        if (existing is not null) return existing;
        var user = new ApplicationUser
        {
            UserName = email, Email = email, EmailConfirmed = true, FullName = fullName,
            TenantId = tenantId, CustomerId = customerId, IsActive = true
        };
        var result = await users.CreateAsync(user, password);
        if (!result.Succeeded) return null;
        await users.AddToRoleAsync(user, role);
        return user;
    }
}
