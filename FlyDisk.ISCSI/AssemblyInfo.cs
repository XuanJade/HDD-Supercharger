using System.Runtime.CompilerServices;

// Gate6 FD-167: exercise upstream client/util helpers without making them public API.
[assembly: InternalsVisibleTo("FlyDisk.UI.Tests")]
