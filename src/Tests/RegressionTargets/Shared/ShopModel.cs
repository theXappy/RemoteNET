// Shared by NetFrameworkShop (net48) and Net10Shop (net10.0).
// Keep this file compatible with C# 7.3 / .NET Framework (no records, no init-only setters).
//
// The regression tests (src/Tests/RemoteNET.RegressionTests) depend on the exact data created by
// ShopState.Build(). If you change it, update ManagedShopTests.cs in the test project too.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RemoteNET.RegressionTargets.Shop
{
    public enum MembershipTier
    {
        Basic = 0,
        Silver = 1,
        Gold = 2,
    }

    public class Customer
    {
        private readonly List<Order> _orders = new List<Order>();

        public Customer(int id, string name, string email, MembershipTier tier)
        {
            Id = id;
            Name = name;
            Email = email;
            Tier = tier;
        }

        public int Id { get; private set; }
        public string Name { get; private set; }
        public string Email { get; set; }
        public MembershipTier Tier { get; set; }
        public IReadOnlyList<Order> Orders => _orders;

        public int OrderCount => _orders.Count;

        internal void AddOrder(Order order) => _orders.Add(order);

        public string DisplayName() => Name + " <" + Email + ">";

        public override string ToString() => "Customer#" + Id + " " + Name;
    }

    public class Product
    {
        public Product(string sku, string title, decimal unitPrice, int stock)
        {
            Sku = sku;
            Title = title;
            UnitPrice = unitPrice;
            Stock = stock;
        }

        public string Sku { get; private set; }
        public string Title { get; private set; }
        public decimal UnitPrice { get; set; }
        public int Stock { get; set; }

        public bool IsInStock() => Stock > 0;

        public override string ToString() => Sku + " (" + Title + ")";
    }

    public class OrderLine
    {
        public OrderLine(Product product, int quantity)
        {
            Product = product;
            Quantity = quantity;
        }

        public Product Product { get; private set; }
        public int Quantity { get; private set; }

        public decimal LineTotal() => Product.UnitPrice * Quantity;
    }

    public class Order
    {
        // Public field on purpose: RemoteNET reads fields and properties through different paths.
        public int OrderNumber;

        private readonly List<OrderLine> _lines = new List<OrderLine>();

        public Order(int orderNumber, Customer customer)
        {
            OrderNumber = orderNumber;
            Customer = customer;
            Notes = new StringBuilder();
        }

        public Customer Customer { get; private set; }
        public StringBuilder Notes { get; private set; }
        public IReadOnlyList<OrderLine> Lines => _lines;

        public void AddLine(Product product, int quantity) => _lines.Add(new OrderLine(product, quantity));

        public int ItemCount() => _lines.Sum(l => l.Quantity);

        public decimal Subtotal() => _lines.Sum(l => l.LineTotal());

        public decimal Total(decimal discountPercent)
        {
            if (discountPercent < 0 || discountPercent > 100)
                throw new ArgumentOutOfRangeException(nameof(discountPercent));
            return Math.Round(Subtotal() * (100 - discountPercent) / 100, 2);
        }

        public void AppendNote(string note) => Notes.AppendLine(note);
    }

    public class ShopService
    {
        private readonly List<Customer> _customers;
        private readonly List<Product> _products;
        private readonly List<Order> _orders;

        public ShopService(List<Customer> customers, List<Product> products, List<Order> orders)
        {
            _customers = customers;
            _products = products;
            _orders = orders;
        }

        public string StoreName = "RemoteNET Regression Shop";

        public int CustomerCount => _customers.Count;
        public int ProductCount => _products.Count;
        public int OrderCount => _orders.Count;

        public Customer FindCustomerByEmail(string email) =>
            _customers.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));

        public Product FindProduct(string sku) => _products.FirstOrDefault(p => p.Sku == sku);

        public decimal Revenue() => _orders.Sum(o => o.Subtotal());

        public int Restock(string sku, int amount)
        {
            Product p = FindProduct(sku);
            if (p == null)
                return -1;
            p.Stock += amount;
            return p.Stock;
        }
    }

    public static class ShopState
    {
        // Static roots keep everything alive for the lifetime of the process so the heap scan is deterministic.
        public static ShopService Service;
        public static List<Customer> Customers;
        public static List<Product> Products;
        public static List<Order> Orders;

        public static void Build()
        {
            Customers = new List<Customer>
            {
                new Customer(1, "Alice Cohen", "alice@example.com", MembershipTier.Gold),
                new Customer(2, "Bob Levi", "bob@example.com", MembershipTier.Basic),
                new Customer(3, "Carmel Mizrahi", "carmel@example.com", MembershipTier.Silver),
            };

            Products = new List<Product>
            {
                new Product("KB-001", "Mechanical Keyboard", 349.90m, 12),
                new Product("MS-002", "Wireless Mouse", 129.50m, 40),
                new Product("MN-003", "27 inch Monitor", 1299.00m, 0),
                new Product("CB-004", "USB-C Cable", 39.90m, 200),
            };

            Orders = new List<Order>();

            Order o1 = new Order(1001, Customers[0]);
            o1.AddLine(Products[0], 1); // 349.90
            o1.AddLine(Products[1], 2); // 259.00
            o1.AppendNote("Gift wrap");
            Customers[0].AddOrder(o1);
            Orders.Add(o1);

            Order o2 = new Order(1002, Customers[2]);
            o2.AddLine(Products[3], 3); // 119.70
            Customers[2].AddOrder(o2);
            Orders.Add(o2);

            Service = new ShopService(Customers, Products, Orders);
        }
    }
}
