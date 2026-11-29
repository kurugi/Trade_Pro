using System.Data;
using System.Globalization;
using System.IO;
using Npgsql;

namespace TradePro;

internal sealed partial class MainWindow
{
    private sealed class PostgresStore(NpgsqlDataSource source) : IDisposable
    {
        private const string Setup = """
            CREATE TABLE IF NOT EXISTS tradepro.app_partners (
                name text PRIMARY KEY, contact text NOT NULL, memo text NOT NULL
            );
            CREATE TABLE IF NOT EXISTS tradepro.app_products (
                name text PRIMARY KEY, price integer NOT NULL CHECK (price > 0)
            );
            CREATE TABLE IF NOT EXISTS tradepro.app_cash_entries (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                entry_date date NOT NULL, customer text NOT NULL, invoice_number text NOT NULL,
                amount bigint NOT NULL CHECK (amount > 0), is_receipt boolean NOT NULL
            );
            CREATE TABLE IF NOT EXISTS tradepro.app_purchase_items (
                purchase_id bigint NOT NULL REFERENCES tradepro.purchases(id) ON DELETE CASCADE,
                line_no integer NOT NULL,
                product text NOT NULL,
                quantity integer NOT NULL CHECK (quantity > 0),
                unit_price_won integer NOT NULL CHECK (unit_price_won > 0),
                PRIMARY KEY (purchase_id, line_no)
            );
            CREATE TABLE IF NOT EXISTS tradepro.app_voucher_numbers (
                number text PRIMARY KEY,
                sale_id bigint UNIQUE REFERENCES tradepro.sales(id) ON DELETE CASCADE,
                purchase_id bigint UNIQUE REFERENCES tradepro.purchases(id) ON DELETE CASCADE,
                cash_id bigint UNIQUE REFERENCES tradepro.app_cash_entries(id) ON DELETE CASCADE,
                CHECK (num_nonnulls(sale_id, purchase_id, cash_id) = 1)
            );
            """;

        public static (PostgresStore Store, Backup Snapshot) Open(DatabaseProfile profile, string password)
        {
            var dataSource = NpgsqlDataSource.Create(profile.Connection(password));
            try
            {
                var store = new PostgresStore(dataSource);
                using var connection = dataSource.OpenConnection();
                using var transaction = connection.BeginTransaction();
                using (var contract = Command(transaction, """
                    SELECT s.id, s.number, s.sale_date, s.customer, s.manager, s.memo, s.paid_won, s.total_won,
                           i.line_no, i.product, i.quantity, i.unit_price_won,
                           p.id, p.purchase_date, p.supplier, p.total_won, p.paid_won, p.balance_won
                    FROM tradepro.sale_balances s
                    JOIN tradepro.sale_items i ON i.sale_id = s.id
                    CROSS JOIN tradepro.purchases p
                    WHERE FALSE
                    """))
                {
                    contract.ExecuteNonQuery();
                }
                using (var function = Command(transaction, "SELECT to_regprocedure('tradepro.receive_payment(bigint,bigint)') IS NOT NULL"))
                {
                    if (function.ExecuteScalar() is not true)
                        throw new InvalidDataException("tradepro.receive_payment(bigint, bigint) 함수가 없습니다.");
                }
                Run(transaction, "SELECT pg_advisory_xact_lock(1730953581)");
                using (var tables = Command(transaction, """
                    SELECT to_regclass('tradepro.app_partners') IS NOT NULL
                       AND to_regclass('tradepro.app_products') IS NOT NULL
                       AND to_regclass('tradepro.app_cash_entries') IS NOT NULL
                       AND to_regclass('tradepro.app_purchase_items') IS NOT NULL
                       AND to_regclass('tradepro.app_voucher_numbers') IS NOT NULL
                    """))
                {
                    if (tables.ExecuteScalar() is not true) Run(transaction, Setup);
                }
                transaction.Commit();
                return (store, Read(connection));
            }
            catch
            {
                dataSource.Dispose();
                throw;
            }
        }

        public Backup Read()
        {
            using var connection = source.OpenConnection();
            return Read(connection);
        }

        private static Backup Read(NpgsqlConnection connection)
        {
            using var transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
            var snapshot = ReadSnapshot(transaction);
            transaction.Commit();
            return snapshot;
        }

        private static Backup ReadSnapshot(NpgsqlTransaction transaction)
        {
            var products = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
            Query(transaction, "SELECT name, price FROM tradepro.app_products ORDER BY name",
                row => products.TryAdd(row.GetString(0), row.GetInt32(1)));

            var saleItems = new Dictionary<long, List<Item>>();
            Query(transaction, """
                SELECT sale_id, product, quantity, unit_price_won
                FROM tradepro.sale_items ORDER BY sale_id, line_no
                """, row =>
            {
                var item = ReadItem(row, saleItems);
                products.TryAdd(item.Product, item.Price);
            });

            var sales = new List<SaleBackup>();
            Query(transaction, """
                SELECT s.id, s.number, s.sale_date, s.customer, s.manager, s.memo, s.paid_won, s.total_won, v.number
                FROM tradepro.sale_balances s LEFT JOIN tradepro.app_voucher_numbers v ON v.sale_id = s.id
                ORDER BY s.sale_date, s.id
                """, row =>
            {
                var items = saleItems.TryGetValue(row.GetInt64(0), out var found) ? found.ToArray() : [];
                var paid = row.GetInt64(6);
                var total = row.GetInt64(7);
                if (paid < 0 || paid > total) throw new InvalidDataException("총액보다 입금액이 큰 매출전표가 있습니다.");
                sales.Add(new SaleBackup(row.GetString(1), Date(row, 2), row.GetString(3), row.GetString(4), row.GetString(5), items, paid, total)
                {
                    VoucherNumber = row.IsDBNull(8) ? null : row.GetString(8)
                });
            });

            var purchaseItems = new Dictionary<long, List<Item>>();
            Query(transaction, """
                SELECT purchase_id, product, quantity, unit_price_won
                FROM tradepro.app_purchase_items ORDER BY purchase_id, line_no
                """, row => ReadItem(row, purchaseItems));

            var purchases = new List<Purchase>();
            Query(transaction, """
                SELECT p.id::bigint, p.purchase_date, p.supplier, p.total_won, p.paid_won, v.number
                FROM tradepro.purchases p LEFT JOIN tradepro.app_voucher_numbers v ON v.purchase_id = p.id
                ORDER BY p.purchase_date, p.id
                """, row =>
            {
                var id = row.GetInt64(0);
                purchases.Add(new Purchase(Date(row, 1), row.GetString(2), row.GetInt64(3), row.GetInt64(4), id.ToString(CultureInfo.InvariantCulture))
                {
                    Items = purchaseItems.GetValueOrDefault(id)?.ToArray() ?? [],
                    VoucherNumber = row.IsDBNull(5) ? null : row.GetString(5)
                });
            });

            var partners = new List<Partner>();
            Query(transaction, "SELECT name, contact, memo FROM tradepro.app_partners ORDER BY name",
                row => partners.Add(new Partner(row.GetString(0), row.GetString(1), row.GetString(2))));
            if (partners.Select(partner => partner.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() != partners.Count)
                throw new InvalidDataException("대소문자만 다른 중복 거래처명이 있습니다.");

            var cash = new List<CashEntry>();
            Query(transaction, """
                SELECT c.entry_date, c.customer, c.invoice_number, c.amount, c.is_receipt, c.id, v.number
                FROM tradepro.app_cash_entries c LEFT JOIN tradepro.app_voucher_numbers v ON v.cash_id = c.id
                ORDER BY c.id
                """, row => cash.Add(new CashEntry(Date(row, 0), row.GetString(1), row.GetString(2), row.GetInt64(3), row.GetBoolean(4))
                {
                    Id = row.GetInt64(5),
                    VoucherNumber = row.IsDBNull(6) ? null : row.GetString(6)
                }));
            var invoicePayments = sales.Select(row => new CashEntry(null, row.Customer, row.Number, row.Paid, true))
                .Concat(purchases.Select(row => new CashEntry(null, row.Supplier, row.Number, row.Paid, false)))
                .ToDictionary(entry => (entry.IsReceipt, entry.Number));
            var recorded = cash.ToLookup(entry => (entry.IsReceipt, entry.Number));
            foreach (var group in recorded)
            {
                if (!invoicePayments.TryGetValue(group.Key, out var invoice) || group.Sum(entry => entry.Amount) > invoice.Amount ||
                    group.Any(entry => entry.Customer != invoice.Customer))
                    throw new InvalidDataException("전표 결제액과 PostgreSQL 입출금 내역이 일치하지 않습니다.");
            }
            foreach (var (key, invoice) in invoicePayments)
            {
                var opening = invoice.Amount - recorded[key].Sum(entry => entry.Amount);
                if (opening > 0) cash.Add(invoice with { Amount = opening });
            }
            return new Backup(1, sales.ToArray(), purchases.ToArray(), cash.ToArray(), partners.ToArray(),
                products.Select(pair => new ProductRow(pair.Key, pair.Value)).ToArray());
        }

        public Backup Restore(Backup snapshot, Action<Backup> saveCurrent)
        {
            var purchaseIds = new Dictionary<string, long>();
            foreach (var row in snapshot.Purchases)
            {
                if (!long.TryParse(row.Number, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
                    id.ToString(CultureInfo.InvariantCulture) != row.Number)
                    throw new InvalidDataException("PostgreSQL 복원에는 숫자로 된 매입전표 번호가 필요합니다. PostgreSQL에서 저장한 백업을 선택하세요.");
                purchaseIds.Add(row.Number, id);
            }

            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
            LockVoucherNumbers(transaction);
            const string tables = """
                tradepro.sales, tradepro.sale_items, tradepro.purchases, tradepro.app_purchase_items,
                tradepro.app_cash_entries, tradepro.app_partners, tradepro.app_products, tradepro.app_voucher_numbers
                """;
            Run(transaction, "LOCK TABLE " + tables + " IN ACCESS EXCLUSIVE MODE");
            saveCurrent(ReadSnapshot(transaction));
            Run(transaction, "TRUNCATE TABLE " + tables + " CONTINUE IDENTITY RESTRICT");

            foreach (var row in snapshot.Sales)
            {
                using var insert = Command(transaction, """
                    INSERT INTO tradepro.sales(number, sale_date, customer, manager, memo)
                    VALUES ($1, $2, $3, $4, $5) RETURNING id
                    """, row.Number, DateOnly.FromDateTime(row.Date), row.Customer, row.Manager, row.Memo);
                var id = (long)insert.ExecuteScalar()!;
                StoreVoucherNumber(transaction, id, row.VoucherNumber);
                WriteSaleItems(transaction, id, row.Items);
                var sale = new Sale(row.Number, row.Date, row.Customer, row.Manager, row.Memo, row.Items, row.Paid, row.Total);
                CheckSaleTotal(transaction, id, sale.Total);
                if (row.Paid > 0)
                    Run(transaction, "UPDATE tradepro.sales SET paid_won = $1 WHERE id = $2", row.Paid, id);
            }
            foreach (var row in snapshot.Purchases)
            {
                var id = purchaseIds[row.Number];
                Run(transaction, """
                    INSERT INTO tradepro.purchases(id, purchase_date, supplier, total_won, paid_won)
                    OVERRIDING SYSTEM VALUE VALUES ($1, $2, $3, $4, $5)
                    """, id, DateOnly.FromDateTime(row.Date), row.Supplier, row.Total, row.Paid);
                StoreVoucherNumber(transaction, id, row.VoucherNumber);
                WritePurchaseItems(transaction, id, row.Items);
            }
            foreach (var row in snapshot.Partners)
                Run(transaction, "INSERT INTO tradepro.app_partners(name, contact, memo) VALUES ($1, $2, $3)", row.Name, row.Contact, row.Memo);
            foreach (var row in snapshot.Products.Where(product => product.Price > 0))
                Run(transaction, "INSERT INTO tradepro.app_products(name, price) VALUES ($1, $2)", row.Name, row.Price);
            foreach (var row in snapshot.Cash.Where(entry => entry.Date.HasValue))
                InsertCashEntry(transaction, row);

            var result = ReadSnapshot(transaction);
            if (snapshot.Products.Any(row => !result.Products.Contains(row)))
                throw new InvalidDataException("백업에 있는 상품의 기본 단가를 복원할 수 없습니다.");
            AdvanceInvoiceSequences(transaction, snapshot.Sales, purchaseIds.Values.DefaultIfEmpty().Max());
            transaction.Commit();
            return result;
        }

        private static void AdvanceInvoiceSequences(NpgsqlTransaction transaction, SaleBackup[] sales, long highestPurchase)
        {
            var highestSale = 0L;
            foreach (var sale in sales)
                if (sale.Number.StartsWith("S-", StringComparison.Ordinal) &&
                    long.TryParse(sale.Number.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    highestSale = Math.Max(highestSale, number);

            var restarts = new List<(string Name, long Value)>();
            using var builder = new NpgsqlCommandBuilder();
            Query(transaction, """
                SELECT n.nspname, c.relname, s.seqstart, pg_sequence_last_value(c.oid::regclass),
                       c.oid = pg_get_serial_sequence('tradepro.purchases', 'id')::regclass
                FROM pg_sequence s JOIN pg_class c ON c.oid = s.seqrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE c.oid = pg_get_serial_sequence('tradepro.purchases', 'id')::regclass
                   OR c.oid IN (
                        SELECT d.refobjid FROM pg_depend d
                        JOIN pg_attrdef a ON a.oid = d.objid
                        JOIN pg_attribute f ON f.attrelid = a.adrelid AND f.attnum = a.adnum
                        WHERE d.classid = 'pg_attrdef'::regclass AND d.refclassid = 'pg_class'::regclass
                          AND a.adrelid = 'tradepro.sales'::regclass AND f.attname = 'number'
                   )
                """, row =>
            {
                var highest = row.GetBoolean(4) ? highestPurchase : highestSale;
                var last = row.IsDBNull(3) ? row.GetInt64(2) - 1 : row.GetInt64(3);
                if (highest >= last && highest > 0)
                    restarts.Add(($"{builder.QuoteIdentifier(row.GetString(0))}.{builder.QuoteIdentifier(row.GetString(1))}", checked(highest + 1)));
            });
            foreach (var (name, value) in restarts)
                Run(transaction, $"ALTER SEQUENCE {name} RESTART WITH {value.ToString(CultureInfo.InvariantCulture)}");
        }

        public (Sale Sale, CashEntry? Receipt) InsertSale(Sale sale, DateTime registeredAt)
        {
            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
            LockVoucherNumbers(transaction);
            string number;
            long id;
            using (var command = Command(transaction, """
                INSERT INTO tradepro.sales(sale_date, customer, manager, memo)
                VALUES ($1, $2, $3, $4) RETURNING id, number
                """, DateOnly.FromDateTime(sale.Date), sale.Customer, sale.Manager, sale.Memo))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read()) throw new InvalidDataException("새 매출전표의 번호를 확인할 수 없습니다.");
                id = reader.GetInt64(0);
                number = reader.GetString(1);
            }

            var voucher = AllocateVoucherNumber(transaction, "S", registeredAt);
            StoreVoucherNumber(transaction, id, voucher);
            WriteSaleItems(transaction, id, sale.Items);
            foreach (var item in sale.Items)
                Run(transaction, "INSERT INTO tradepro.app_products(name, price) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING", item.Product, item.Price);
            CheckSaleTotal(transaction, id, sale.Total);
            CashEntry? receipt = null;
            if (sale.Paid > 0)
            {
                ReceivePayment(transaction, id, sale.Paid);
                receipt = RegisterCash(transaction, new CashEntry(registeredAt.Date, sale.Customer, number, sale.Paid, true), registeredAt);
            }
            transaction.Commit();
            return (new Sale(number, sale.Date, sale.Customer, sale.Manager, sale.Memo, sale.Items, sale.Paid) { VoucherNumber = voucher }, receipt);
        }

        public (Purchase Purchase, CashEntry? Payment) InsertPurchase(Purchase purchase, DateTime registeredAt)
        {
            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
            LockVoucherNumbers(transaction);
            using var command = Command(transaction, """
                INSERT INTO tradepro.purchases(purchase_date, supplier, total_won)
                VALUES ($1, $2, $3) RETURNING id::bigint
                """, DateOnly.FromDateTime(purchase.Date), purchase.Supplier, purchase.Total);
            if (command.ExecuteScalar() is not long id)
                throw new InvalidDataException("새 매입전표의 번호를 확인할 수 없습니다.");

            WritePurchaseItems(transaction, id, purchase.Items);
            var number = id.ToString(CultureInfo.InvariantCulture);
            var voucher = AllocateVoucherNumber(transaction, "P", registeredAt);
            StoreVoucherNumber(transaction, id, voucher);
            CashEntry? payment = null;
            if (purchase.Paid > 0)
            {
                PayPurchase(transaction, id, purchase.Supplier, purchase.Paid, previous: 0);
                payment = RegisterCash(transaction, new CashEntry(registeredAt.Date, purchase.Supplier, number, purchase.Paid, false), registeredAt);
            }
            transaction.Commit();
            return (purchase with { Number = number, VoucherNumber = voucher }, payment);
        }

        private static void CheckSaleTotal(NpgsqlTransaction transaction, long id, long expected)
        {
            using var check = Command(transaction, "SELECT total_won FROM tradepro.sale_balances WHERE id = $1", id);
            if (check.ExecuteScalar() is not long total || total != expected)
                throw new InvalidDataException("전표의 합계와 PostgreSQL에서 계산한 합계가 다릅니다.");
        }

        private static void WriteSaleItems(NpgsqlTransaction transaction, long id, Item[] items) =>
            WriteItems(transaction, id, items, """
                INSERT INTO tradepro.sale_items(sale_id, line_no, product, quantity, unit_price_won)
                VALUES ($1, $2, $3, $4, $5)
                """);

        private static void WritePurchaseItems(NpgsqlTransaction transaction, long id, Item[] items) =>
            WriteItems(transaction, id, items, """
                INSERT INTO tradepro.app_purchase_items(purchase_id, line_no, product, quantity, unit_price_won)
                VALUES ($1, $2, $3, $4, $5)
                """);

        private static void WriteItems(NpgsqlTransaction transaction, long id, Item[] items, string sql)
        {
            for (var i = 0; i < items.Length; i++)
            {
                var item = items[i];
                Run(transaction, sql, id, i + 1, item.Product, item.Quantity, item.Price);
            }
        }

        public CashEntry RecordCash(CashEntry entry, long previous, DateTime registeredAt)
        {
            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
            LockVoucherNumbers(transaction);
            if (entry.IsReceipt)
            {
                using var sale = Command(transaction, """
                    SELECT id FROM tradepro.sales WHERE number = $1 AND paid_won = $2 AND customer = $3 FOR UPDATE
                    """, entry.Number, previous, entry.Customer);
                if (sale.ExecuteScalar() is not long id)
                    throw new InvalidDataException("매출전표의 입금액 또는 거래처가 변경되었습니다.");
                ReceivePayment(transaction, id, entry.Amount);
            }
            else
            {
                if (!long.TryParse(entry.Number, out var id)) throw new InvalidDataException("매입전표 번호가 올바르지 않습니다.");
                PayPurchase(transaction, id, entry.Customer, entry.Amount, previous);
            }
            var saved = RegisterCash(transaction, entry, registeredAt);
            transaction.Commit();
            return saved;
        }

        public void UndoCash(CashEntry entry, long previous)
        {
            if (entry.Id is not long cashId || entry.Date is not DateTime date)
                throw new InvalidDataException("취소할 입출금 내역을 확인할 수 없습니다.");
            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var changed = entry.IsReceipt
                ? Run(transaction, """
                    UPDATE tradepro.sales SET paid_won = paid_won - $1
                    WHERE number = $2 AND customer = $3 AND paid_won = $4 AND paid_won >= $1
                    """, entry.Amount, entry.Number, entry.Customer, previous)
                : Run(transaction, """
                    UPDATE tradepro.purchases SET paid_won = paid_won - $1
                    WHERE id = $2 AND supplier = $3 AND paid_won = $4 AND paid_won >= $1
                    """, entry.Amount, PurchaseId(entry.Number), entry.Customer, previous);
            if (changed != 1) throw new InvalidDataException("전표의 결제액 또는 거래처가 변경되었습니다.");
            var removed = Run(transaction, """
                DELETE FROM tradepro.app_cash_entries
                WHERE id = $1 AND entry_date = $2 AND customer = $3 AND invoice_number = $4 AND amount = $5 AND is_receipt = $6
                """, cashId, DateOnly.FromDateTime(date), entry.Customer, entry.Number, entry.Amount, entry.IsReceipt);
            if (removed != 1) throw new InvalidDataException("취소할 입출금 내역이 변경되었습니다.");
            transaction.Commit();
        }

        public void UndoInvoice(LedgerRow row)
        {
            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
            int removed;
            if (row.Sale is Sale sale)
            {
                using var find = Command(transaction, """
                    SELECT id FROM tradepro.sales
                    WHERE number = $1 AND customer = $2 AND sale_date = $3 AND paid_won = 0 FOR UPDATE
                    """, sale.Number, sale.Customer, DateOnly.FromDateTime(sale.Date));
                if (find.ExecuteScalar() is not long id) throw new InvalidDataException("매출전표가 변경되었거나 입금 내역이 있습니다.");
                EnsureNoCash(transaction, sale.Number, true);
                CheckSaleTotal(transaction, id, sale.Total);
                Run(transaction, "DELETE FROM tradepro.sale_items WHERE sale_id = $1", id);
                removed = Run(transaction, "DELETE FROM tradepro.sales WHERE id = $1", id);
            }
            else if (row.Purchase is Purchase purchase)
            {
                var id = PurchaseId(purchase.Number);
                using var find = Command(transaction, """
                    SELECT id FROM tradepro.purchases
                    WHERE id = $1 AND supplier = $2 AND purchase_date = $3 AND total_won = $4 AND paid_won = 0 FOR UPDATE
                    """, id, purchase.Supplier, DateOnly.FromDateTime(purchase.Date), purchase.Total);
                if (find.ExecuteScalar() is not long) throw new InvalidDataException("매입전표가 변경되었거나 출금 내역이 있습니다.");
                EnsureNoCash(transaction, purchase.Number, false);
                Run(transaction, "DELETE FROM tradepro.app_purchase_items WHERE purchase_id = $1", id);
                removed = Run(transaction, "DELETE FROM tradepro.purchases WHERE id = $1", id);
            }
            else throw new InvalidDataException("취소할 전표를 확인할 수 없습니다.");

            if (removed != 1) throw new InvalidDataException("취소할 전표가 변경되었습니다.");
            transaction.Commit();
        }

        private static void EnsureNoCash(NpgsqlTransaction transaction, string number, bool receipt)
        {
            using var command = Command(transaction, """
                SELECT EXISTS(SELECT 1 FROM tradepro.app_cash_entries WHERE invoice_number = $1 AND is_receipt = $2)
                """, number, receipt);
            if (command.ExecuteScalar() is true) throw new InvalidDataException("연결된 입출금 내역을 먼저 취소하세요.");
        }

        private static long PurchaseId(string number) =>
            long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? id : throw new InvalidDataException("매입전표 번호가 올바르지 않습니다.");

        private static void ReceivePayment(NpgsqlTransaction transaction, long id, long amount) =>
            Run(transaction, "SELECT tradepro.receive_payment($1, $2)", id, amount);

        private static void PayPurchase(NpgsqlTransaction transaction, long id, string supplier, long amount, long previous)
        {
            var changed = Run(transaction, """
                UPDATE tradepro.purchases SET paid_won = paid_won + $1
                WHERE id = $2 AND paid_won = $3 AND supplier = $4 AND $1 BETWEEN 1 AND balance_won
                """, amount, id, previous, supplier);
            if (changed != 1) throw new InvalidDataException("매입전표의 지급액 또는 거래처가 변경되었거나 잔액이 부족합니다.");
        }

        private static void LockVoucherNumbers(NpgsqlTransaction transaction) =>
            Run(transaction, "SELECT pg_advisory_xact_lock(1730953582)");

        private static string AllocateVoucherNumber(NpgsqlTransaction transaction, string prefix, DateTime registeredAt)
        {
            var stem = VoucherStem(prefix, registeredAt);
            var numbers = new List<string>();
            Query(transaction, "SELECT number FROM tradepro.app_voucher_numbers WHERE number LIKE $1",
                row => numbers.Add(row.GetString(0)), stem + "%");
            return NextVoucherNumber(stem, numbers);
        }

        private static void StoreVoucherNumber(NpgsqlTransaction transaction, long id, string? number)
        {
            if (number is null) return;
            var column = number[0] switch
            {
                'S' => "sale_id",
                'P' => "purchase_id",
                'I' or 'O' => "cash_id",
                _ => throw new InvalidDataException("전표 번호의 앞코드가 올바르지 않습니다.")
            };
            Run(transaction, $"INSERT INTO tradepro.app_voucher_numbers(number, {column}) VALUES ($1, $2)", number, id);
        }

        private static CashEntry RegisterCash(NpgsqlTransaction transaction, CashEntry entry, DateTime registeredAt)
        {
            var numbered = entry with { VoucherNumber = AllocateVoucherNumber(transaction, entry.IsReceipt ? "I" : "O", registeredAt) };
            return numbered with { Id = InsertCashEntry(transaction, numbered) };
        }

        private static long InsertCashEntry(NpgsqlTransaction transaction, CashEntry entry)
        {
            using var command = Command(transaction, """
                INSERT INTO tradepro.app_cash_entries(entry_date, customer, invoice_number, amount, is_receipt)
                VALUES ($1, $2, $3, $4, $5) RETURNING id
                """, DateOnly.FromDateTime(entry.Date!.Value), entry.Customer, entry.Number, entry.Amount, entry.IsReceipt);
            var id = (long)command.ExecuteScalar()!;
            StoreVoucherNumber(transaction, id, entry.VoucherNumber);
            return id;
        }

        public void SavePartner(Partner partner)
        {
            using var command = source.CreateCommand("""
                INSERT INTO tradepro.app_partners(name, contact, memo) VALUES ($1, $2, $3)
                ON CONFLICT (name) DO UPDATE SET contact = excluded.contact, memo = excluded.memo
                """);
            Parameters(command, partner.Name, partner.Contact, partner.Memo);
            command.ExecuteNonQuery();
        }

        public void SaveProduct(string name, int price, bool update)
        {
            const string insert = "INSERT INTO tradepro.app_products(name, price) VALUES ($1, $2)";
            const string conflict = " ON CONFLICT (name) ";
            using var command = source.CreateCommand(insert + conflict + (update ? "DO UPDATE SET price = excluded.price" : "DO NOTHING"));
            Parameters(command, name, price);
            if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("이미 등록된 상품입니다.");
        }

        public void Dispose() => source.Dispose();

        private static DateTime Date(NpgsqlDataReader row, int index)
        {
            var date = row.GetFieldValue<DateOnly>(index);
            if (date > DateOnly.MaxValue.AddDays(-30)) throw new InvalidDataException("지원 범위를 벗어난 거래일자가 있습니다.");
            return date.ToDateTime(TimeOnly.MinValue);
        }

        private static Item ReadItem(NpgsqlDataReader row, Dictionary<long, List<Item>> invoiceItems)
        {
            var id = row.GetInt64(0);
            var item = new Item(row.GetString(1), row.GetInt32(2), row.GetInt32(3));
            if (!invoiceItems.TryGetValue(id, out var items)) invoiceItems.Add(id, items = []);
            items.Add(item);
            return item;
        }

        private static int Run(NpgsqlTransaction transaction, string sql, params object[] values)
        {
            using var command = Command(transaction, sql, values);
            return command.ExecuteNonQuery();
        }

        private static void Query(NpgsqlTransaction transaction, string sql, Action<NpgsqlDataReader> visit, params object[] values)
        {
            using var command = Command(transaction, sql, values);
            using var reader = command.ExecuteReader();
            while (reader.Read()) visit(reader);
        }

        private static NpgsqlCommand Command(NpgsqlTransaction transaction, string sql, params object[] values)
        {
            var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
            Parameters(command, values);
            return command;
        }

        private static void Parameters(NpgsqlCommand command, params object[] values)
        {
            foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
    }
}
