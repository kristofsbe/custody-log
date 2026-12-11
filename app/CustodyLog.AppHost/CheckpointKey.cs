using Azure.Core;
using Azure.Provisioning;
using Azure.Provisioning.KeyVault;
using Azure.Provisioning.Primitives;

/// <summary>
/// A key in a key vault (<c>Microsoft.KeyVault/vaults/keys</c>). Azure.Provisioning.KeyVault 1.1.0 has
/// vaults and secrets but no key type, so the few properties the checkpoint key needs are declared here.
/// </summary>
internal sealed class CheckpointKey(string bicepIdentifier)
    : ProvisionableResource(
        bicepIdentifier,
        new ResourceType("Microsoft.KeyVault/vaults/keys"),
        "2023-07-01"
    )
{
    private BicepValue<string>? _name;
    private BicepValue<string>? _keyType;
    private BicepValue<string>? _curveName;
    private BicepList<string>? _keyOperations;
    private BicepValue<bool>? _exportable;
    private ResourceReference<KeyVaultService>? _parent;

    /// <summary>Key name: also the key id written into checkpoints.</summary>
    public BicepValue<string> Name
    {
        get
        {
            Initialize();
            return _name!;
        }
        set
        {
            Initialize();
            _name!.Assign(value);
        }
    }

    /// <summary><c>EC</c> (software) or <c>EC-HSM</c>.</summary>
    public BicepValue<string> KeyType
    {
        get
        {
            Initialize();
            return _keyType!;
        }
        set
        {
            Initialize();
            _keyType!.Assign(value);
        }
    }

    /// <summary><c>P-256</c> for ES256.</summary>
    public BicepValue<string> CurveName
    {
        get
        {
            Initialize();
            return _curveName!;
        }
        set
        {
            Initialize();
            _curveName!.Assign(value);
        }
    }

    /// <summary>Allowed operations; the checkpoint key only signs and verifies.</summary>
    public BicepList<string> KeyOperations
    {
        get
        {
            Initialize();
            return _keyOperations!;
        }
    }

    /// <summary>False: the private key never leaves the vault.</summary>
    public BicepValue<bool> Exportable
    {
        get
        {
            Initialize();
            return _exportable!;
        }
        set
        {
            Initialize();
            _exportable!.Assign(value);
        }
    }

    /// <summary>The vault that holds the key.</summary>
    public KeyVaultService? Parent
    {
        get
        {
            Initialize();
            return _parent!.Value;
        }
        set
        {
            Initialize();
            _parent!.Value = value;
        }
    }

    protected override void DefineProvisionableProperties()
    {
        base.DefineProvisionableProperties();
        _name = DefineProperty<string>(nameof(Name), ["name"], isRequired: true);
        _keyType = DefineProperty<string>(nameof(KeyType), ["properties", "kty"]);
        _curveName = DefineProperty<string>(nameof(CurveName), ["properties", "curveName"]);
        _keyOperations = DefineListProperty<string>(
            nameof(KeyOperations),
            ["properties", "keyOps"]
        );
        _exportable = DefineProperty<bool>(
            nameof(Exportable),
            ["properties", "attributes", "exportable"]
        );
        _parent = DefineResource<KeyVaultService>(nameof(Parent), ["parent"], isRequired: true);
    }
}
