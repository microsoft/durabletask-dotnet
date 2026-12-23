// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.Entities.Tests;

public class EntityInstanceIdTests
{
    [Fact]
    public void Ctor_ValidNameAndKey_FormatsInstanceId()
    {
        var entityId = new EntityInstanceId("entity", "key1");
        Assert.Equal("@entity@key1", entityId.ToString());
    }

    [Fact]
    public void Ctor_UppercaseName_NormalizesToLowercase()
    {
        var entityId = new EntityInstanceId("Entity", "key1");
        Assert.Equal("entity", entityId.Name);
        Assert.Equal("@entity@key1", entityId.ToString());
    }

    [Fact]
    public void Ctor_NameContainsAtSymbol_Throws()
    {
        Assert.Throws<ArgumentException>(() => new EntityInstanceId("entity@name", "key1"));
    }

    [Fact]
    public void Ctor_ExceedsMaxLength_Throws()
    {
        string longName = new string('a', 50);
        string longKey = new string('b', 51);
        Assert.Throws<ArgumentException>(() => new EntityInstanceId(longName, longKey));
    }

    [Fact]
    public void Ctor_EqualsMaxLength_Succeeds()
    {
        string longName = new string('a', 49);
        string longKey = new string('b', 49);
        var entityId = new EntityInstanceId(longName, longKey);
        Assert.Equal($"@{longName}@{longKey}", entityId.ToString());
    }

    [Fact]
    public void FromString_Valid_ParsesNameAndKey()
    {
        var entityId = EntityInstanceId.FromString("@entity@key1");
        Assert.Equal("entity", entityId.Name);
        Assert.Equal("key1", entityId.Key);
    }

    [Fact]
    public void FromString_Invalid_Throws()
    {
        Assert.Throws<ArgumentException>(() => EntityInstanceId.FromString("invalid"));
        Assert.Throws<ArgumentException>(() => EntityInstanceId.FromString("@entitykey1"));
        Assert.Throws<ArgumentException>(() => EntityInstanceId.FromString("@@key1"));
        Assert.Throws<ArgumentException>(() => EntityInstanceId.FromString($"@entity@{new string('a', 100)}"));
    }
}
