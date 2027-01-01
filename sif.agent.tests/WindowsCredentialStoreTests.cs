using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public class WindowsCredentialStoreTests
{
    [Fact]
    public async Task StoreRetrieveDelete_RoundTripsSecret()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var store = new WindowsCredentialStore();
        var key = $"test-{Guid.NewGuid():N}";
        const string secret = "sk-test-æøå-🔑-\"quoted\" /pass:x";

        try
        {
            Assert.False(await store.ExistsAsync(key));
            Assert.Null(await store.RetrieveAsync(key));

            Assert.True(await store.StoreAsync(key, secret));
            Assert.True(await store.ExistsAsync(key));
            Assert.Equal(secret, await store.RetrieveAsync(key));

            Assert.True(await store.StoreAsync(key, "updated"));
            Assert.Equal("updated", await store.RetrieveAsync(key));
        }
        finally
        {
            Assert.True(await store.DeleteAsync(key));
        }

        Assert.False(await store.ExistsAsync(key));
        Assert.True(await store.DeleteAsync(key)); // deleting a missing key is not an error
    }
}
