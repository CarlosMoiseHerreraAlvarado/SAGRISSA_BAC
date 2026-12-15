using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Services;
using Xunit;

namespace Sagrisa.UnitTests;

public class PwaMetadataStoreTests
{
    [Fact]
    public async Task Idempotency_AtomicReservation_RejectsDuplicateAndReturnsReference()
    {
        var store = new InMemoryPwaMetadataStore();
        var requestId = Guid.NewGuid();

        var first = await store.TryReserveIdempotencyAsync("pedido", requestId, "230099");
        var second = await store.TryReserveIdempotencyAsync("pedido", requestId, "230100");
        var reference = await store.GetIdempotencyReferenceAsync("pedido", requestId);

        Assert.True(first);
        Assert.False(second);
        Assert.Equal("230099", reference);
    }

    [Fact]
    public async Task OrderMetadata_AndApprovals_RoundTripWithoutSqlDdl()
    {
        var store = new InMemoryPwaMetadataStore();
        var orderId = Guid.NewGuid();

        await store.SaveOrderMetadataAsync(new OrderMetadataRecord("230099", orderId, 13.6929m, -89.2182m, "Bodega Norte", DateTime.UtcNow));
        var meta = await store.GetOrderMetadataAsync("230099");

        Assert.NotNull(meta);
        Assert.Equal(13.6929m, meta!.Latitud);
        Assert.Equal(-89.2182m, meta.Longitud);

        await store.UpsertApprovalAsync(new Aprobacion
        {
            NumPedido = "230099",
            CodCliente = "SVC0941",
            CodVendedor = "SVLCHIQUILLO",
            Monto = 500m,
            Motivo = "Precio debajo del base",
            Estado = "pending",
            CreatedAt = DateTime.UtcNow
        });

        var pending = await store.GetPendingApprovalsAsync();
        Assert.Single(pending);

        var decided = await store.DecideApprovalAsync("230099", "approved", Guid.NewGuid(), "Autorizado por gerencia");
        Assert.True(decided);
        Assert.Empty(await store.GetPendingApprovalsAsync());
    }

    [Fact]
    public async Task CobroMetadata_RoundTripAndBatchLookup_PreservesEvidenceAndReference()
    {
        var store = new InMemoryPwaMetadataStore();

        await store.SaveCobroMetadataAsync(new CobroMetadataRecord(
            "CI004546",
            "cobros/ci004546/comprobante.png",
            "firmado-cliente",
            "REF-BANCO-9988",
            DateTime.UtcNow));

        var map = await store.GetCobroMetadataMapAsync(["CI004546", "CI999999"]);
        Assert.Single(map);
        Assert.True(map.TryGetValue("CI004546", out var meta));
        Assert.Equal("cobros/ci004546/comprobante.png", meta!.ComprobanteUrl);
        Assert.Equal("firmado-cliente", meta.FirmaUrl);
        Assert.Equal("REF-BANCO-9988", meta.ReferenciaDetalle);
    }
}
