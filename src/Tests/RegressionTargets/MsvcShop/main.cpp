// Regression target: a native MSVC C++ app with RTTI (/GR) enabled.
//
// RemoteNET discovers native types through MSVC RTTI (Complete Object Locators referenced from
// vftables), so every class here is polymorphic. Instances are heap-allocated and kept alive in a
// global so RemoteNET's heap scan finds an exact, known number of each.
//
// The regression tests (src/Tests/RemoteNET.RegressionTests) depend on the counts below. If you change
// them, update MsvcShopTests.cs in the test project too.

#include <windows.h>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#ifndef _CPPRTTI
#error "MsvcShop must be compiled with RTTI enabled (/GR)."
#endif

// Exporting the classes mirrors how many real-world MSVC DLLs/apps look, and gives RemoteNET
// export symbols to discover methods from (in addition to the vftables).
#define SHOP_API __declspec(dllexport)

namespace Shop
{
    class SHOP_API Entity
    {
    public:
        explicit Entity(int id) : m_id(id) {}
        virtual ~Entity() {}
        virtual const char* Kind() const = 0;
        virtual std::string Describe() const { return std::string(Kind()) + "#" + std::to_string(m_id); }
        int GetId() const { return m_id; }

    protected:
        int m_id;
    };

    class SHOP_API Customer : public Entity
    {
    public:
        Customer(int id, const char* name, int loyaltyPoints)
            : Entity(id), m_name(name), m_loyaltyPoints(loyaltyPoints) {}
        const char* Kind() const override { return "Customer"; }
        std::string Describe() const override { return Entity::Describe() + " " + m_name; }
        int GetLoyaltyPoints() const { return m_loyaltyPoints; }
        void AddLoyaltyPoints(int points) { m_loyaltyPoints += points; }
        bool IsNamed(const char* name) const { return m_name == name; }

    private:
        std::string m_name;
        int m_loyaltyPoints;
    };

    class SHOP_API Product : public Entity
    {
    public:
        Product(int id, const char* sku, double price, int stock)
            : Entity(id), m_sku(sku), m_price(price), m_stock(stock) {}
        const char* Kind() const override { return "Product"; }
        virtual double PriceFor(int quantity) const { return m_price * quantity; }
        int GetStock() const { return m_stock; }

    protected:
        std::string m_sku;
        double m_price;
        int m_stock;
    };

    class SHOP_API DigitalProduct : public Product
    {
    public:
        DigitalProduct(int id, const char* sku, double price, const char* downloadUrl)
            : Product(id, sku, price, /*stock*/ 1000000), m_downloadUrl(downloadUrl) {}
        const char* Kind() const override { return "DigitalProduct"; }
        double PriceFor(int quantity) const override { return quantity > 1 ? m_price * quantity * 0.9 : m_price; }

    private:
        std::string m_downloadUrl;
    };

    namespace Billing
    {
        class SHOP_API Invoice : public Entity
        {
        public:
            Invoice(int id, Customer* customer, double amount)
                : Entity(id), m_customer(customer), m_amount(amount) {}
            const char* Kind() const override { return "Invoice"; }
            double GetAmount() const { return m_amount; }
            Customer* GetCustomer() const { return m_customer; }

        private:
            Customer* m_customer;
            double m_amount;
        };
    }

    class SHOP_API Inventory
    {
    public:
        virtual ~Inventory() {}
        void Add(Product* p) { m_products.push_back(p); }
        virtual size_t Count() const { return m_products.size(); }

    private:
        std::vector<Product*> m_products;
    };
}

// Global roots: nothing is freed unless a test asks for it (see CommandLoop), so the heap scan sees a stable picture.
static std::vector<Shop::Entity*> g_entities;
static Shop::Inventory* g_inventory = nullptr;

static void BuildShop()
{
    // 3 x Customer
    auto* alice = new Shop::Customer(1, "Alice Cohen", 1200);
    auto* bob = new Shop::Customer(2, "Bob Levi", 0);
    auto* carmel = new Shop::Customer(3, "Carmel Mizrahi", 450);

    // 3 x Product (exact type, not counting the derived DigitalProduct)
    auto* keyboard = new Shop::Product(101, "KB-001", 349.90, 12);
    auto* mouse = new Shop::Product(102, "MS-002", 129.50, 40);
    auto* monitor = new Shop::Product(103, "MN-003", 1299.00, 0);

    // 2 x DigitalProduct
    auto* ebook = new Shop::DigitalProduct(201, "EB-001", 49.00, "https://example.com/ebook");
    auto* license = new Shop::DigitalProduct(202, "LC-002", 199.00, "https://example.com/license");

    // 2 x Billing::Invoice
    auto* inv1 = new Shop::Billing::Invoice(9001, alice, keyboard->PriceFor(1) + mouse->PriceFor(2));
    auto* inv2 = new Shop::Billing::Invoice(9002, carmel, license->PriceFor(1));

    g_entities = { alice, bob, carmel, keyboard, mouse, monitor, ebook, license, inv1, inv2 };

    // 1 x Inventory (not an Entity, its own polymorphic root)
    g_inventory = new Shop::Inventory();
    g_inventory->Add(keyboard);
    g_inventory->Add(mouse);
    g_inventory->Add(monitor);
    g_inventory->Add(ebook);
    g_inventory->Add(license);
}

// Commands from the test harness on STDIN, one per line:
//   DELETE 0x<address>   deletes that entity through its base pointer (virtual destructor + operator delete),
//                        then prints "DELETED 0x<address>".
// Used to check that objects pinned by RemoteNET survive their owner deleting them.
static DWORD WINAPI CommandLoop(LPVOID)
{
    char line[256];
    while (fgets(line, sizeof(line), stdin) != nullptr)
    {
        unsigned long long address = 0;
        if (sscanf_s(line, "DELETE 0x%llX", &address) != 1)
            continue;
        for (size_t i = 0; i < g_entities.size(); ++i)
        {
            if ((uintptr_t)g_entities[i] != (uintptr_t)address)
                continue;
            Shop::Entity* victim = g_entities[i];
            g_entities.erase(g_entities.begin() + i);
            delete victim;
            break;
        }
        printf("DELETED 0x%llX\n", address);
        fflush(stdout);
    }
    return 0;
}

int main(int argc, char** argv)
{
    int maxLifetimeMinutes = 15;
    if (argc > 1)
    {
        int parsed = atoi(argv[1]);
        if (parsed > 0)
            maxLifetimeMinutes = parsed;
    }

    BuildShop();

    // Virtual calls through the base pointer: keeps the optimizer from removing objects/vftables.
    for (Shop::Entity* e : g_entities)
        printf("%s\n", e->Describe().c_str());
    printf("Inventory count: %zu\n", g_inventory->Count());

    // Ground truth for the tests: the exact address and dynamic type of every object we created.
    // Format: OBJ <namespace::type> 0x<address>
    for (Shop::Entity* e : g_entities)
    {
        const char* ns = (strcmp(e->Kind(), "Invoice") == 0) ? "Shop::Billing::" : "Shop::";
        printf("OBJ %s%s 0x%llX\n", ns, e->Kind(), (unsigned long long)(uintptr_t)e);
    }
    printf("OBJ Shop::Inventory 0x%llX\n", (unsigned long long)(uintptr_t)g_inventory);
    printf("PID: %lu\n", GetCurrentProcessId());
    printf("REMOTENET_TARGET_READY\n");
    fflush(stdout);

    CloseHandle(CreateThread(nullptr, 0, CommandLoop, nullptr, 0, nullptr));

    ULONGLONG deadline = GetTickCount64() + (ULONGLONG)maxLifetimeMinutes * 60 * 1000;
    while (GetTickCount64() < deadline)
        Sleep(250);

    // Never reached in tests (the harness kills us), but keeps the roots "used".
    printf("%zu\n", g_entities.size() + g_inventory->Count());
    return 0;
}
