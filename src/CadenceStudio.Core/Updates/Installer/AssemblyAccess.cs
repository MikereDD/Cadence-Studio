using System.Runtime.CompilerServices;

// Lets the transport tests drive the production HTTPS feed over a loopback TLS server.
[assembly: InternalsVisibleTo("CadenceStudio.InstallerUpdate.Tests")]
[assembly: InternalsVisibleTo("CadenceStudio.InstallerFeed.Tests")]
