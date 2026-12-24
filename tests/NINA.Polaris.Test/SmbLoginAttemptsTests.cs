// N.I.N.A. Polaris
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This program is free software: you can redistribute it and/or modify it
// under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT
// ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or
// FITNESS FOR A PARTICULAR PURPOSE. See the GNU Affero General Public License
// for more details. You should have received a copy of the license along with
// this program. If not, see <https://www.gnu.org/licenses/>.

using NINA.Polaris.Services.Storage;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>Which logins an SMB connection tries. A blank user name is a guest
/// login: "guest" goes first, because Samba refuses to write inside the folders
/// that an anonymous session creates.</summary>
[TestFixture]
public class SmbLoginAttemptsTests {
    [TestCase("", "")]
    [TestCase(null, null)]
    [TestCase("  ", "")]
    [TestCase("", "left over from before")]
    public void WithoutUser_TriesGuestThenAnonymous(string? user, string? password) {
        Assert.That(SmbStorageTarget.LoginAttempts(user, password),
            Is.EqualTo(new[] { ("guest", ""), ("", "") }));
    }

    [TestCase("astro", "secret")]
    [TestCase("astro", "")]
    public void WithUser_TriesOnlyThatUser(string user, string password) {
        Assert.That(SmbStorageTarget.LoginAttempts(user, password),
            Is.EqualTo(new[] { (user, password) }));
    }
}
