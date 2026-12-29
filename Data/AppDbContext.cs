using Microsoft.EntityFrameworkCore;
using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.AspNetCore.DataProtection;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Data;

namespace EntregasApi.Data;

public class AppDbContext : DbContext
{
    private const int DefaultBusinessId = 1;
    private readonly ICurrentTenant? _tenant;
    private readonly IDataProtector? _mercadoPagoTokenProtector;
    private readonly IDataProtector? _payoutAccountProtector;

    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public AppDbContext(
        DbContextOptions<AppDbContext> options,
        ICurrentTenant tenant,
        IDataProtectionProvider dataProtectionProvider) : base(options)
    {
        _tenant = tenant;
        _mercadoPagoTokenProtector = dataProtectionProvider.CreateProtector("EntregasApi.Business.MercadoPagoAccessToken");
        _payoutAccountProtector = dataProtectionProvider.CreateProtector("EntregasApi.PayoutAccount.AccountNumber");
    }

    public int ActiveBusinessId => _tenant?.ActiveBusinessId ?? DefaultBusinessId;

    // Tablas existentes
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Business> Businesses => Set<Business>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderConsolidation> OrderConsolidations => Set<OrderConsolidation>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<DeliveryRoute> DeliveryRoutes => Set<DeliveryRoute>();
    public DbSet<Delivery> Deliveries => Set<Delivery>();
    public DbSet<DeliveryEvidence> DeliveryEvidences => Set<DeliveryEvidence>();
    public DbSet<AppSettings> AppSettings => Set<AppSettings>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<Investment> Investments => Set<Investment>();
    public DbSet<DriverExpense> DriverExpenses => Set<DriverExpense>();

    // --- NUEVAS TABLAS ---
    public DbSet<CashRegisterSession> CashRegisterSessions => Set<CashRegisterSession>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<TandaProduct> TandaProducts => Set<TandaProduct>();
    public DbSet<Tanda> Tandas => Set<Tanda>();
    public DbSet<TandaParticipant> TandaParticipants => Set<TandaParticipant>();
    public DbSet<TandaParticipantItem> TandaParticipantItems => Set<TandaParticipantItem>();
    public DbSet<TandaPayment> TandaPayments => Set<TandaPayment>();
    public DbSet<TandaPaymentProof> TandaPaymentProofs => Set<TandaPaymentProof>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<LoyaltyTransaction> LoyaltyTransactions => Set<LoyaltyTransaction>();
    public DbSet<LoyaltyReward> LoyaltyRewards => Set<LoyaltyReward>();
    public DbSet<PushSubscriptionModel> PushSubscriptions => Set<PushSubscriptionModel>();
    public DbSet<OrderPayment> OrderPayments => Set<OrderPayment>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<PayoutAccount> PayoutAccounts => Set<PayoutAccount>();
    public DbSet<SalesPeriod> SalesPeriods => Set<SalesPeriod>();
    public DbSet<OrderPackage> OrderPackages => Set<OrderPackage>();
    public DbSet<OrderReminder> OrderReminders => Set<OrderReminder>();
    public DbSet<OrderPaymentReport> OrderPaymentReports => Set<OrderPaymentReport>();
    public DbSet<FcmToken> FcmTokens => Set<FcmToken>();
    public DbSet<OrderRating> OrderRatings => Set<OrderRating>();

    // Inventario físico y tarjetas NFC de bodega
    public DbSet<InventoryBox> InventoryBoxes => Set<InventoryBox>();
    public DbSet<InventoryItem> InventoryItems => Set<InventoryItem>();
    public DbSet<InventoryMovement> InventoryMovements => Set<InventoryMovement>();
    public DbSet<InventoryCountSession> InventoryCountSessions => Set<InventoryCountSession>();
    public DbSet<InventoryCountEntry> InventoryCountEntries => Set<InventoryCountEntry>();
    public DbSet<InventoryLabelPrint> InventoryLabelPrints => Set<InventoryLabelPrint>();

    // Etiquetas versionadas e impresión de bolsas
    public DbSet<LabelTemplate> LabelTemplates => Set<LabelTemplate>();
    public DbSet<LabelTemplateVersion> LabelTemplateVersions => Set<LabelTemplateVersion>();
    public DbSet<LabelAsset> LabelAssets => Set<LabelAsset>();
    public DbSet<LabelPrintJob> LabelPrintJobs => Set<LabelPrintJob>();
    public DbSet<LabelPrintJobItem> LabelPrintJobItems => Set<LabelPrintJobItem>();

    // Analítica auto-alojada de enlaces de pedido (/o/{token}).
    public DbSet<LinkEvent> LinkEvents => Set<LinkEvent>();

    // Sorteos
    public DbSet<Raffle> Raffles => Set<Raffle>();
    public DbSet<RaffleParticipant> RaffleParticipants => Set<RaffleParticipant>();
    public DbSet<RaffleEntry> RaffleEntries => Set<RaffleEntry>();
    public DbSet<RaffleDraw> RaffleDraws => Set<RaffleDraw>();

    // Identidad multi-señal de clientas
    public DbSet<ClientAlias> ClientAliases => Set<ClientAlias>();
    public DbSet<ClientMergeAudit> ClientMergeAudits => Set<ClientMergeAudit>();
    public DbSet<ClientClaimAudit> ClientClaimAudits => Set<ClientClaimAudit>();
    public DbSet<OrderMergeAudit> OrderMergeAudits => Set<OrderMergeAudit>();

    // Comunidad de tienda (seguir, push nativo, en vivo, novedades)
    public DbSet<StoreFollower> StoreFollowers => Set<StoreFollower>();
    public DbSet<BuyerDeviceToken> BuyerDeviceTokens => Set<BuyerDeviceToken>();
    public DbSet<LiveAnnouncement> LiveAnnouncements => Set<LiveAnnouncement>();
    public DbSet<StorePost> StorePosts => Set<StorePost>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Account>(entity =>
        {
            entity.HasIndex(a => a.Phone)
                  .IsUnique()
                  .HasFilter("\"Phone\" IS NOT NULL");

            entity.HasIndex(a => a.FirebaseUid)
                  .IsUnique()
                  .HasFilter("\"FirebaseUid\" IS NOT NULL");

            entity.HasIndex(a => a.Email)
                  .IsUnique()
                  .HasFilter("\"Email\" IS NOT NULL");

            entity.Property(a => a.CreatedAt)
                  .HasDefaultValueSql("NOW()");

            entity.Property(a => a.LegalVersion)
                  .HasMaxLength(32);

            entity.Property(a => a.SellerTrialDeviceHash)
                  .HasMaxLength(64);

            entity.Property(a => a.SellerTrialRestrictionReason)
                  .HasMaxLength(40);

            entity.HasIndex(a => a.SellerTrialDeviceHash)
                  .IsUnique()
                  .HasFilter("\"SellerTrialDeviceHash\" IS NOT NULL");

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_Accounts_IdentityMethod",
                "\"Phone\" IS NOT NULL OR \"FirebaseUid\" IS NOT NULL OR \"Email\" IS NOT NULL"));
        });

        modelBuilder.Entity<Business>(entity =>
        {
            entity.HasIndex(b => b.Slug).IsUnique();

            entity.Property(b => b.PlanTier)
                  .HasDefaultValue("Básico");

            entity.Property(b => b.PendingPlanTier)
                  .HasMaxLength(40);

            entity.Property(b => b.SubscriptionStatus)
                  .HasConversion<string>()
                  .HasMaxLength(40)
                  .HasDefaultValue(SubscriptionStatus.Active);

            entity.Property(b => b.IsActive)
                  .HasDefaultValue(true);

            entity.Property(b => b.SubscriptionPeriodMonths)
                  .HasDefaultValue(1);

            entity.Property(b => b.CreatedAt)
                  .HasDefaultValueSql("NOW()");

            entity.Property(b => b.GeocodingRegion)
                  .HasDefaultValue("Nuevo Laredo, Tamaulipas, MX");

            entity.Property(b => b.BrandPrimaryColor)
                  .HasDefaultValue("#6C4AE0");

            entity.Property(b => b.MercadoPagoAccessToken)
                  .HasConversion(
                      token => ProtectMercadoPagoToken(token),
                      token => UnprotectMercadoPagoToken(token));
        });

        modelBuilder.Entity<Membership>(entity =>
        {
            entity.HasIndex(m => new { m.AccountId, m.BusinessId })
                  .IsUnique();

            entity.Property(m => m.CreatedAt)
                  .HasDefaultValueSql("NOW()");

            entity.HasOne(m => m.Account)
                  .WithMany(a => a.Memberships)
                  .HasForeignKey(m => m.AccountId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(m => m.Business)
                  .WithMany(b => b.Memberships)
                  .HasForeignKey(m => m.BusinessId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.HasIndex(t => t.AccountId);
            entity.Property(t => t.CreatedAt).HasDefaultValueSql("NOW()");
            entity.HasOne(t => t.Account)
                  .WithMany()
                  .HasForeignKey(t => t.AccountId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Order>()
            .HasIndex(o => o.AccessToken)
            .IsUnique();

        // El tenant público se resuelve exclusivamente a partir de este token;
        // debe ser único entre todos los negocios, no solo dentro de cada uno.
        modelBuilder.Entity<Tanda>()
            .HasIndex(t => t.AccessToken)
            .IsUnique()
            .HasDatabaseName("IX_tandas_access_token");

        modelBuilder.Entity<Order>()
            .HasIndex(o => new { o.BusinessId, o.OrderNumber })
            .IsUnique()
            .HasDatabaseName("IX_Orders_BusinessId_OrderNumber");

        modelBuilder.Entity<DeliveryRoute>()
            .HasIndex(r => r.DriverToken)
            .IsUnique();

        modelBuilder.Entity<Client>()
            .HasIndex(c => new { c.BusinessId, c.Name })
            .IsUnique();

        // Identidad multi-señal: campos normalizados + alias
        modelBuilder.Entity<Client>(entity =>
        {
            entity.Property(c => c.NormalizedName)
                  .IsRequired()
                  .HasDefaultValue(string.Empty);

            entity.HasIndex(c => c.NormalizedPhone)
                  .HasDatabaseName("IX_Clients_NormalizedPhone");

            entity.HasMany(c => c.Aliases)
                  .WithOne(a => a.Client!)
                  .HasForeignKey(a => a.ClientId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(c => c.Account)
                  .WithMany()
                  .HasForeignKey(c => c.AccountId)
                  .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(c => c.AccountId)
                  .HasDatabaseName("IX_Clients_AccountId");
        });

        modelBuilder.Entity<ClientAlias>(entity =>
        {
            entity.HasIndex(a => new { a.BusinessId, a.NormalizedAlias })
                  .IsUnique()
                  .HasDatabaseName("IX_ClientAliases_NormalizedAlias");

            entity.HasIndex(a => a.ClientId)
                  .HasDatabaseName("IX_ClientAliases_ClientId");
        });

        modelBuilder.Entity<ClientClaimAudit>(entity =>
        {
            entity.HasIndex(a => new { a.AccountId, a.ClientId })
                  .IsUnique()
                  .HasDatabaseName("IX_ClientClaimAudits_Account_Client");

            entity.HasIndex(a => a.AccountId)
                  .HasDatabaseName("IX_ClientClaimAudits_AccountId");

            entity.HasIndex(a => a.ClientId)
                  .HasDatabaseName("IX_ClientClaimAudits_ClientId");

            entity.Property(a => a.ClaimedAt)
                  .HasDefaultValueSql("NOW()");
        });

        modelBuilder.Entity<TandaParticipant>(entity =>
        {
            entity.HasIndex(tp => new { tp.TandaId, tp.AssignedTurn })
                  .IsUnique()
                  .HasDatabaseName("IX_TandaParticipant_Tanda_Turn");

            // El enlace personal de la participante resuelve el tenant sin sesión; debe ser globalmente único.
            entity.HasIndex(tp => tp.PublicAccessToken)
                  .IsUnique()
                  .HasDatabaseName("IX_TandaParticipant_PublicAccessToken");
        });

        modelBuilder.Entity<TandaParticipantItem>(entity =>
        {
            entity.HasIndex(i => i.ParticipantId);
            entity.HasIndex(i => i.ProductId);

            entity.HasOne(i => i.Participant)
                  .WithMany(p => p.Items)
                  .HasForeignKey(i => i.ParticipantId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(i => i.Product)
                  .WithMany()
                  .HasForeignKey(i => i.ProductId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TandaPayment>(entity =>
        {
            entity.HasIndex(p => p.DeliveryRouteId);

            entity.HasOne(p => p.DeliveryRoute)
                  .WithMany()
                  .HasForeignKey(p => p.DeliveryRouteId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TandaPaymentProof>(entity =>
        {
            entity.HasIndex(p => new { p.ParticipantId, p.WeekNumber })
                  .HasDatabaseName("IX_TandaPaymentProof_Participant_Week");

            entity.HasIndex(p => p.Status)
                  .HasDatabaseName("IX_TandaPaymentProof_Status");

            entity.HasIndex(p => p.TandaId);
            entity.HasIndex(p => p.RegisteredPaymentId);

            entity.HasOne(p => p.Participant)
                  .WithMany(tp => tp.PaymentProofs)
                  .HasForeignKey(p => p.ParticipantId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(p => p.Tanda)
                  .WithMany()
                  .HasForeignKey(p => p.TandaId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(p => p.RegisteredPayment)
                  .WithMany()
                  .HasForeignKey(p => p.RegisteredPaymentId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        // --- RELACIONES & CONFIGURACIONES ---

        // One-to-many: Order -> Deliveries (OrderId es nullable para soportar deliveries de tanda).
        // Un pedido puede acumular varios intentos de entrega a lo largo del tiempo; el
        // fallido se queda ligado a su ruta original y uno nuevo se crea para el reintento.
        modelBuilder.Entity<Order>()
            .HasMany(o => o.Deliveries)
            .WithOne(d => d.Order)
            .HasForeignKey(d => d.OrderId)
            .IsRequired(false);

        // Delivery -> TandaParticipant (many-to-one opcional; XOR con OrderId)
        modelBuilder.Entity<Delivery>(entity =>
        {
            entity.HasOne(d => d.TandaParticipant)
                  .WithMany()
                  .HasForeignKey(d => d.TandaParticipantId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(d => d.TandaParticipantId);

            // Garantiza el XOR: exactamente uno de OrderId / TandaParticipantId debe estar presente.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_Deliveries_OrderXorTanda",
                "(\"OrderId\" IS NOT NULL AND \"TandaParticipantId\" IS NULL) OR " +
                "(\"OrderId\" IS NULL AND \"TandaParticipantId\" IS NOT NULL)"));
        });

        // Order -> Payments (1:N)
        modelBuilder.Entity<Order>()
            .HasMany(o => o.Payments)
            .WithOne(p => p.Order)
            .HasForeignKey(p => p.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        // Order -> MergedIntoOrder (self-referencing, opcional): SetNull en vez de cascada/bloqueo
        // porque un pedido "vigente" no debería impedir borrarse ni arrastrar en cascada a los
        // cascarones que se fusionaron dentro de él.
        modelBuilder.Entity<Order>()
            .HasOne(o => o.MergedIntoOrder)
            .WithMany()
            .HasForeignKey(o => o.MergedIntoOrderId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Order>()
            .HasIndex(o => o.MergedIntoOrderId);

        modelBuilder.Entity<OrderConsolidation>(entity =>
        {
            entity.HasIndex(consolidation => new { consolidation.BusinessId, consolidation.CreatedAtUtc })
                .HasDatabaseName("IX_OrderConsolidations_BusinessId_CreatedAtUtc");

            entity.HasMany(consolidation => consolidation.Orders)
                .WithOne(order => order.OrderConsolidation)
                .HasForeignKey(order => order.OrderConsolidationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OrderMergeAudit>(entity =>
        {
            entity.HasIndex(a => a.SourceOrderId);
            entity.HasIndex(a => a.TargetOrderId);
            entity.HasIndex(a => a.MergedAt);
        });

        modelBuilder.Entity<OrderPayment>(entity =>
        {
            entity.HasIndex(p => p.OrderId);
            entity.HasIndex(p => p.Date);

            entity.HasOne(p => p.CashRegisterSession)
                  .WithMany(s => s.Payments)
                  .HasForeignKey(p => p.CashRegisterSessionId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PayoutAccount>(entity =>
        {
            entity.ToTable("PayoutAccounts");

            entity.Property(p => p.Kind)
                  .HasConversion<string>()
                  .HasMaxLength(30);

            entity.Property(p => p.AccountNumber)
                  .HasMaxLength(700)
                  .HasConversion(
                      number => ProtectPayoutAccountNumber(number),
                      number => UnprotectPayoutAccountNumber(number));

            entity.Property(p => p.IsActive)
                  .HasDefaultValue(true);

            entity.Property(p => p.CreatedAt)
                  .HasDefaultValueSql("NOW()");

            entity.Property(p => p.UpdatedAt)
                  .HasDefaultValueSql("NOW()");

            entity.HasIndex(p => new { p.BusinessId, p.IsActive, p.IsDefault })
                  .HasDatabaseName("IX_PayoutAccounts_Business_Default");
        });

        modelBuilder.Entity<CashRegisterSession>(entity =>
        {
            entity.HasOne(s => s.Account)
                  .WithMany()
                  .HasForeignKey(s => s.AccountId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Product>()
            .HasIndex(p => new { p.BusinessId, p.SKU })
            .IsUnique();
        // Order -> Packages (1:N)
        modelBuilder.Entity<Order>()
            .HasMany(o => o.Packages)
            .WithOne(p => p.Order)
            .HasForeignKey(p => p.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<OrderPackage>(entity =>
        {
            entity.HasIndex(p => p.QrCodeValue).IsUnique();
            entity.HasIndex(p => p.OrderId); // Útil cuando pidas "Todas las bolsas de la orden X"
        });

        modelBuilder.Entity<OrderReminder>(entity =>
        {
            entity.HasIndex(r => r.OrderId).IsUnique();
            entity.HasIndex(r => new { r.SentAt, r.RemindAt });
            entity.HasOne(r => r.Order)
                  .WithMany()
                  .HasForeignKey(r => r.OrderId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OrderPaymentReport>(entity =>
        {
            entity.HasIndex(r => r.OrderId);
            entity.HasIndex(r => new { r.BusinessId, r.Status, r.CreatedAt });
            entity.HasOne(r => r.Order)
                  .WithMany(o => o.PaymentReports)
                  .HasForeignKey(r => r.OrderId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InventoryBox>(entity =>
        {
            entity.HasIndex(box => new { box.BusinessId, box.Code })
                .IsUnique()
                .HasFilter("\"IsArchived\" = FALSE");
            entity.HasIndex(box => box.NfcToken).IsUnique();
            entity.HasIndex(box => box.NfcTagUid)
                .IsUnique()
                .HasFilter("\"NfcTagUid\" IS NOT NULL");
            entity.HasMany(box => box.Items)
                .WithOne(item => item.InventoryBox)
                .HasForeignKey(item => item.InventoryBoxId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(box => box.Movements)
                .WithOne(movement => movement.InventoryBox)
                .HasForeignKey(movement => movement.InventoryBoxId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(box => box.CountSessions)
                .WithOne(session => session.InventoryBox)
                .HasForeignKey(session => session.InventoryBoxId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InventoryItem>(entity =>
        {
            entity.HasIndex(item => item.InventoryBoxId);
            entity.HasIndex(item => new { item.BusinessId, item.LabelCode }).IsUnique();
            entity.HasOne(item => item.InventoryBox)
                .WithMany(box => box.Items)
                .HasForeignKey(item => item.InventoryBoxId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InventoryMovement>(entity =>
        {
            entity.HasIndex(movement => new { movement.InventoryBoxId, movement.OccurredAt });
            entity.HasIndex(movement => movement.TransferGroupId);
            entity.HasOne(movement => movement.InventoryItem)
                .WithMany(item => item.Movements)
                .HasForeignKey(movement => movement.InventoryItemId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<InventoryCountSession>(entity =>
        {
            entity.HasIndex(session => new { session.InventoryBoxId, session.CountedAt });
            entity.HasMany(session => session.Entries)
                .WithOne(entry => entry.InventoryCountSession)
                .HasForeignKey(entry => entry.InventoryCountSessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InventoryCountEntry>(entity =>
        {
            entity.HasIndex(entry => new { entry.InventoryCountSessionId, entry.InventoryItemId }).IsUnique();
        });

        modelBuilder.Entity<InventoryLabelPrint>(entity =>
        {
            entity.HasIndex(print => new { print.BusinessId, print.RequestedAt });
            entity.HasIndex(print => new { print.BusinessId, print.Kind, print.TargetId });
            entity.HasOne(print => print.LabelTemplateVersion)
                .WithMany()
                .HasForeignKey(print => print.LabelTemplateVersionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LabelTemplate>(entity =>
        {
            entity.HasIndex(template => new { template.BusinessId, template.Name })
                .IsUnique()
                .HasFilter("\"IsArchived\" = FALSE");
            entity.HasIndex(template => new { template.BusinessId, template.Kind, template.MediaSize, template.IsDefault })
                .IsUnique()
                .HasFilter("\"IsDefault\" = TRUE AND \"IsArchived\" = FALSE");
            entity.HasOne(template => template.PublishedVersion)
                .WithMany()
                .HasForeignKey(template => template.PublishedVersionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LabelTemplateVersion>(entity =>
        {
            entity.HasIndex(version => new { version.LabelTemplateId, version.VersionNumber }).IsUnique();
            entity.HasOne(version => version.LabelTemplate)
                .WithMany(template => template.Versions)
                .HasForeignKey(version => version.LabelTemplateId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LabelAsset>(entity =>
        {
            entity.HasIndex(asset => new { asset.BusinessId, asset.Name })
                .IsUnique()
                .HasFilter("\"IsArchived\" = FALSE");
        });

        modelBuilder.Entity<LabelPrintJob>(entity =>
        {
            entity.HasIndex(job => new { job.BusinessId, job.RequestedAt });
            entity.HasOne(job => job.LabelTemplateVersion)
                .WithMany()
                .HasForeignKey(job => job.LabelTemplateVersionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LabelPrintJobItem>(entity =>
        {
            entity.HasIndex(item => new { item.LabelPrintJobId, item.Sequence }).IsUnique();
            entity.HasIndex(item => new { item.BusinessId, item.OrderPackageId });
            entity.HasOne(item => item.LabelPrintJob)
                .WithMany(job => job.Items)
                .HasForeignKey(item => item.LabelPrintJobId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<OrderPackage>()
                .WithMany()
                .HasForeignKey(item => item.OrderPackageId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Proveedores e Inversiones
        modelBuilder.Entity<Supplier>(entity =>
        {
            entity.HasIndex(s => s.Name);
            entity.HasMany(s => s.Investments)
                  .WithOne(i => i.Supplier)
                  .HasForeignKey(i => i.SupplierId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // SalesPeriods
        modelBuilder.Entity<SalesPeriod>(entity =>
        {
            entity.HasIndex(p => p.IsActive);

            entity.HasMany(p => p.Orders)
                  .WithOne(o => o.SalesPeriod)
                  .HasForeignKey(o => o.SalesPeriodId)
                  .OnDelete(DeleteBehavior.SetNull);

            entity.HasMany(p => p.Investments)
                  .WithOne(i => i.SalesPeriod)
                  .HasForeignKey(i => i.SalesPeriodId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Investment>(entity =>
        {
            entity.HasIndex(i => i.SupplierId);
            entity.HasIndex(i => i.SalesPeriodId);
            entity.HasIndex(i => i.Date);
        });

        // Gastos de Chofer
        modelBuilder.Entity<DriverExpense>(entity =>
        {
            entity.HasIndex(e => e.DeliveryRouteId);
            entity.HasIndex(e => e.Date);
            entity.HasOne(e => e.DeliveryRoute)
                  .WithMany()
                  .HasForeignKey(e => e.DeliveryRouteId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // Chat
        modelBuilder.Entity<ChatMessage>(entity =>
        {
            entity.HasOne(m => m.DeliveryRoute)
                  .WithMany(r => r.ChatMessages)
                  .HasForeignKey(m => m.DeliveryRouteId)
                  .OnDelete(DeleteBehavior.SetNull); // Keep messages if route is deleted

            entity.HasOne(m => m.Delivery)
                  .WithMany()
                  .HasForeignKey(m => m.DeliveryId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // Loyalty (Puntos)
        modelBuilder.Entity<LoyaltyTransaction>()
            .HasOne(t => t.Client)
            .WithMany() // Si quieres lista en Client, agrégala allá, si no déjalo así
            .HasForeignKey(t => t.ClientId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<AppSettings>()
            .HasIndex(s => s.BusinessId)
            .IsUnique();

        modelBuilder.Entity<FcmToken>(entity =>
        {
            entity.ToTable("FcmTokens");
            entity.HasIndex(e => e.Token).IsUnique();
            entity.HasIndex(e => e.Role);
            entity.HasIndex(e => e.DriverRouteToken);
            entity.Property(e => e.Role).HasDefaultValue("driver");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("NOW()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("NOW()");
        });

        modelBuilder.Entity<StoreFollower>(entity =>
        {
            entity.HasIndex(f => new { f.BusinessId, f.AccountId }).IsUnique();
            entity.HasIndex(f => f.AccountId);
        });

        // NO es ITenantOwned (una compradora sigue N tiendas con el mismo
        // dispositivo) — se configura a mano, igual que RefreshToken.
        modelBuilder.Entity<BuyerDeviceToken>(entity =>
        {
            entity.HasIndex(t => t.Token).IsUnique();
            entity.HasIndex(t => t.AccountId);
        });

        // El historial se consulta por cuenta + destinatario (clienta vs. dueña).
        modelBuilder.Entity<Notification>(entity =>
        {
            entity.Property(n => n.Audience).HasDefaultValue(NotificationAudience.Buyer);
            entity.HasIndex(n => new { n.AccountId, n.Audience })
                  .HasDatabaseName("IX_Notifications_AccountId_Audience");
        });

        modelBuilder.Entity<PushSubscriptionModel>(entity =>
        {
            entity.ToTable("PushSubscriptions");

            entity.HasIndex(e => e.Endpoint)
                  .IsUnique();

            entity.HasIndex(e => new { e.Role, e.ClientId })
                  .HasDatabaseName("IX_PushSub_Role_ClientId");

            entity.HasIndex(e => new { e.Role, e.DriverRouteToken })
                  .HasDatabaseName("IX_PushSub_Role_DriverToken");

            entity.HasIndex(e => new { e.Role, e.AccountId })
                  .HasDatabaseName("IX_PushSub_Role_AccountId");

            entity.Property(e => e.Role)
                  .HasDefaultValue("client");

            entity.Property(e => e.CreatedAt)
                  .HasDefaultValueSql("NOW()");
        });

        // Sorteos
        modelBuilder.Entity<Raffle>(entity =>
        {
            entity.HasIndex(r => r.Status);
            entity.HasIndex(r => r.RaffleDate);
            entity.HasIndex(r => r.TandaId);

            entity.HasOne(r => r.Winner)
                  .WithMany()
                  .HasForeignKey(r => r.WinnerId)
                  .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(r => r.Tanda)
                  .WithMany()
                  .HasForeignKey(r => r.TandaId)
                  .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(r => r.PrizeProduct)
                  .WithMany()
                  .HasForeignKey(r => r.PrizeProductId)
                  .OnDelete(DeleteBehavior.SetNull);

            entity.HasMany(r => r.Participants)
                  .WithOne(p => p.Raffle)
                  .HasForeignKey(p => p.RaffleId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(r => r.Entries)
                  .WithOne(e => e.Raffle)
                  .HasForeignKey(e => e.RaffleId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(r => r.Draws)
                  .WithOne(d => d.Raffle)
                  .HasForeignKey(d => d.RaffleId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RaffleParticipant>(entity =>
        {
            entity.HasIndex(p => new { p.RaffleId, p.ClientId })
                  .IsUnique()
                  .HasDatabaseName("IX_RaffleParticipant_Raffle_Client");

            entity.HasOne(p => p.Client)
                  .WithMany()
                  .HasForeignKey(p => p.ClientId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RaffleEntry>(entity =>
        {
            entity.HasIndex(e => e.OrderId);
            entity.HasIndex(e => new { e.RaffleId, e.ClientId });

            entity.HasOne(e => e.Client)
                  .WithMany()
                  .HasForeignKey(e => e.ClientId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Order)
                  .WithMany()
                  .HasForeignKey(e => e.OrderId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RaffleDraw>(entity =>
        {
            entity.HasIndex(d => d.RaffleId);
            entity.HasIndex(d => d.DrawDate);

            entity.HasOne(d => d.Winner)
                  .WithMany()
                  .HasForeignKey(d => d.WinnerId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // Analítica de enlaces de pedido (auto-alojada)
        modelBuilder.Entity<LinkEvent>(entity =>
        {
            entity.HasIndex(e => e.OrderAccessToken)
                  .HasDatabaseName("IX_LinkEvents_OrderAccessToken");

            entity.HasIndex(e => e.Event)
                  .HasDatabaseName("IX_LinkEvents_Event");

            entity.HasIndex(e => e.CreatedAt)
                  .HasDatabaseName("IX_LinkEvents_CreatedAt");

            entity.Property(e => e.CreatedAt)
                  .HasDefaultValueSql("NOW()");
        });

        ApplyTenantOwnership(modelBuilder);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTenantOwnedEntities();
        var pendingOrders = PendingOrdersWithoutNumber();
        var shouldCloseConnection = OpenConnectionForOrderNumberLocksIfNeeded(pendingOrders);
        var lockedKeys = LockOrderNumberCounters(pendingOrders);
        try
        {
            AssignOrderNumbers(pendingOrders);
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        finally
        {
            UnlockOrderNumberCounters(lockedKeys);
            CloseConnectionForOrderNumberLocksIfNeeded(shouldCloseConnection);
        }
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        StampTenantOwnedEntities();
        var pendingOrders = PendingOrdersWithoutNumber();
        var shouldCloseConnection = await OpenConnectionForOrderNumberLocksIfNeededAsync(
            pendingOrders,
            cancellationToken);
        var lockedKeys = await LockOrderNumberCountersAsync(pendingOrders, cancellationToken);
        try
        {
            await AssignOrderNumbersAsync(pendingOrders, cancellationToken);
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        finally
        {
            await UnlockOrderNumberCountersAsync(lockedKeys);
            CloseConnectionForOrderNumberLocksIfNeeded(shouldCloseConnection);
        }
    }

    private void ApplyTenantOwnership(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes()
                     .Where(t => typeof(ITenantOwned).IsAssignableFrom(t.ClrType)))
        {
            var entity = modelBuilder.Entity(entityType.ClrType);

            entity.Property(nameof(ITenantOwned.BusinessId))
                  .IsRequired()
                  .HasDefaultValue(DefaultBusinessId);

            entity.HasIndex(nameof(ITenantOwned.BusinessId));

            entity.HasOne(typeof(Business), navigationName: null)
                  .WithMany()
                  .HasForeignKey(nameof(ITenantOwned.BusinessId))
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasQueryFilter(BuildTenantFilter(entityType.ClrType));
        }
    }

    private LambdaExpression BuildTenantFilter(Type entityType)
    {
        var parameter = Expression.Parameter(entityType, "e");
        var businessId = Expression.Property(parameter, nameof(ITenantOwned.BusinessId));
        var activeBusinessId = Expression.Property(Expression.Constant(this), nameof(ActiveBusinessId));

        return Expression.Lambda(Expression.Equal(businessId, activeBusinessId), parameter);
    }

    private void StampTenantOwnedEntities()
    {
        foreach (var entry in ChangeTracker.Entries<ITenantOwned>())
        {
            if (entry.State == EntityState.Added && entry.Entity.BusinessId == 0)
            {
                entry.Entity.BusinessId = ActiveBusinessId;
            }
        }
    }

    private void AssignOrderNumbers(
        List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Order>> pending)
    {
        foreach (var group in pending.GroupBy(e => e.Entity.BusinessId))
        {
            var next = Orders
                .IgnoreQueryFilters()
                .Where(o => o.BusinessId == group.Key)
                .Select(o => (int?)o.OrderNumber)
                .Max() ?? 0;

            foreach (var entry in group)
            {
                entry.Entity.OrderNumber = ++next;
            }
        }
    }

    private async Task AssignOrderNumbersAsync(
        List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Order>> pending,
        CancellationToken cancellationToken)
    {
        foreach (var group in pending.GroupBy(e => e.Entity.BusinessId))
        {
            var next = await Orders
                .IgnoreQueryFilters()
                .Where(o => o.BusinessId == group.Key)
                .Select(o => (int?)o.OrderNumber)
                .MaxAsync(cancellationToken) ?? 0;

            foreach (var entry in group)
            {
                entry.Entity.OrderNumber = ++next;
            }
        }
    }

    private List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Order>> PendingOrdersWithoutNumber() =>
        ChangeTracker
            .Entries<Order>()
            .Where(e => e.State == EntityState.Added && e.Entity.OrderNumber <= 0)
            .OrderBy(e => e.Entity.CreatedAt)
            .ThenBy(e => e.Entity.ClientId)
            .ToList();

    private bool UsesPostgres =>
        Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

    private bool OpenConnectionForOrderNumberLocksIfNeeded(
        List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Order>> pending)
    {
        if (pending.Count == 0 || !UsesPostgres) return false;
        var connection = Database.GetDbConnection();
        if (connection.State == ConnectionState.Open) return false;
        Database.OpenConnection();
        return true;
    }

    private async Task<bool> OpenConnectionForOrderNumberLocksIfNeededAsync(
        List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Order>> pending,
        CancellationToken cancellationToken)
    {
        if (pending.Count == 0 || !UsesPostgres) return false;
        var connection = Database.GetDbConnection();
        if (connection.State == ConnectionState.Open) return false;
        await Database.OpenConnectionAsync(cancellationToken);
        return true;
    }

    private void CloseConnectionForOrderNumberLocksIfNeeded(bool shouldClose)
    {
        if (shouldClose) Database.CloseConnection();
    }

    private List<long> LockOrderNumberCounters(
        List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Order>> pending)
    {
        if (pending.Count == 0 || !UsesPostgres) return [];
        var keys = pending
            .Select(e => OrderNumberLockKey(e.Entity.BusinessId))
            .Distinct()
            .Order()
            .ToList();
        foreach (var key in keys)
        {
            Database.ExecuteSqlRaw("SELECT pg_advisory_lock({0})", key);
        }
        return keys;
    }

    private async Task<List<long>> LockOrderNumberCountersAsync(
        List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Order>> pending,
        CancellationToken cancellationToken)
    {
        if (pending.Count == 0 || !UsesPostgres) return [];
        var keys = pending
            .Select(e => OrderNumberLockKey(e.Entity.BusinessId))
            .Distinct()
            .Order()
            .ToList();
        foreach (var key in keys)
        {
            await Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_lock({0})",
                [key],
                cancellationToken);
        }
        return keys;
    }

    private void UnlockOrderNumberCounters(List<long> keys)
    {
        foreach (var key in keys.AsEnumerable().Reverse())
        {
            Database.ExecuteSqlRaw("SELECT pg_advisory_unlock({0})", key);
        }
    }

    private async Task UnlockOrderNumberCountersAsync(List<long> keys)
    {
        foreach (var key in keys.AsEnumerable().Reverse())
        {
            await Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock({0})", key);
        }
    }

    private static long OrderNumberLockKey(int businessId) =>
        44_000_000_000L + businessId;

    private string? ProtectMercadoPagoToken(string? token)
    {
        return string.IsNullOrWhiteSpace(token) || _mercadoPagoTokenProtector is null
            ? token
            : _mercadoPagoTokenProtector.Protect(token);
    }

    private string? UnprotectMercadoPagoToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || _mercadoPagoTokenProtector is null)
        {
            return token;
        }

        try
        {
            return _mercadoPagoTokenProtector.Unprotect(token);
        }
        catch (CryptographicException)
        {
            return token;
        }
    }

    private string ProtectPayoutAccountNumber(string number)
    {
        return string.IsNullOrWhiteSpace(number) || _payoutAccountProtector is null
            ? number
            : _payoutAccountProtector.Protect(number);
    }

    private string UnprotectPayoutAccountNumber(string number)
    {
        if (string.IsNullOrWhiteSpace(number) || _payoutAccountProtector is null)
        {
            return number;
        }

        try
        {
            return _payoutAccountProtector.Unprotect(number);
        }
        catch (CryptographicException)
        {
            return number;
        }
    }
}
