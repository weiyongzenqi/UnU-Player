using System.Net.Security;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WebDavTransportTests
{
    [Fact]
    public void TlsValidationCallbackReadsDynamicSwitchPerInvocation()
    {
        var allowInsecure = false;
        var sender = new object();
        var callback = WebDavHttpTransport.CreateTlsValidationCallback(() => allowInsecure);

        Assert.False(callback(sender, null, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(callback(sender, null, null, SslPolicyErrors.None));

        allowInsecure = true;
        Assert.True(callback(sender, null, null, SslPolicyErrors.RemoteCertificateChainErrors));

        allowInsecure = false;
        Assert.False(callback(sender, null, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void ResetSharedReplacesAndDisposesOldTransport()
    {
        WebDavHttpTransport.ResetShared();
        try
        {
            var first = WebDavHttpTransport.Shared;
            Assert.Same(first, WebDavHttpTransport.Shared);
            WebDavHttpTransport.ResetShared();
            Assert.True(first.IsDisposed);
            var second = WebDavHttpTransport.Shared;
            Assert.NotSame(first, second);
            Assert.False(second.IsDisposed);
        }
        finally
        {
            WebDavHttpTransport.ResetShared();
        }
    }
}
