using System.Data;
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
            var products = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
            Query(transaction, "SELECT name, price FROM tradepro.app_products ORDER BY name",
                row => products.TryAdd(row.GetString(0), row.GetInt32(1)));

            var saleItems = new Dictionary<long, List<Item>>();
            Query(transaction, """
                SELECT sale_id, product, quantity, unit_price_won
                FROM tradepro.sale_items ORDER BY sale_id, line_no
                """, row =>
            {
                var id = row.GetInt64(0);
                var item = new Item(row.GetString(1), row.GetInt32(2), row.GetInt32(3));
                if (!saleItems.TryGetValue(id, out var items)) saleItems.Add(id, items = []);
                items.Add(item);
                products.TryAdd(item.Product, item.Price);
            });

            var sales = new List<SaleBackup>();
            Query(transaction, """
                SELECT id, number, sale_date, customer, manager, memo, paid_won, total_won
                FROM tradepro.sale_balances ORDER BY sale_date, id
                """, row =>
            {
                var items = saleItems.TryGetValue(row.GetInt64(0), out var found) ? found.ToArray() : [];
                var paid = row.GetInt64(6);
                var total = row.GetInt64(7);
                if (paid < 0 || paid > total) throw new InvalidDataException("총액보다 입금액이 큰 매출전표가 있습니다.");
                sales.Add(new SaleBackup(row.GetString(1), Date(row, 2), row.GetString(3), row.GetString(4), row.GetString(5), items, paid, total));
            });

            var purchases = new List<Purchase>();
            Query(transaction, """
                SELECT purchase_date, supplier, total_won, paid_won, id::text
                FROM tradepro.purchases ORDER BY purchase_date, id
                """, row => purchases.Add(new Purchase(Date(row, 0), row.GetString(1), row.GetInt64(2), row.GetInt64(3), row.GetString(4))));

            var partners = new List<Partner>();
            Query(transaction, "SELECT name, contact, memo FROM tradepro.app_partners ORDER BY name",
                row => partners.Add(new Partner(row.GetString(0), row.GetString(1), row.GetString(2))));
            if (partners.Select(partner => partner.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() != partners.Count)
                throw new InvalidDataException("대소문자만 다른 중복 거래처명이 있습니다.");

            var cash = new List<CashEntry>();
            Query(transaction, """
                SELECT entry_date, customer, invoice_number, amount, is_receipt
                FROM tradepro.app_cash_entries ORDER BY id
                """, row => cash.Add(new CashEntry(Date(row, 0), row.GetString(1), row.GetString(2), row.GetInt64(3), row.GetBoolean(4))));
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
            transaction.Commit();
            return new Backup(1, sales.ToArray(), purchases.ToArray(), cash.ToArray(), partners.ToArray(),
                products.Select(pair => new ProductRow(pair.Key, pair.Value)).ToArray());
        }

        public string InsertSale(Sale sale)
        {
            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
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

            for (var i = 0; i < sale.Items.Length; i++)
            {
                var item = sale.Items[i];
                Run(transaction, """
                    INSERT INTO tradepro.sale_items(sale_id, line_no, product, quantity, unit_price_won)
                    VALUES ($1, $2, $3, $4, $5)
                    """, id, i + 1, item.Product, item.Quantity, item.Price);
                Run(transaction, "INSERT INTO tradepro.app_products(name, price) VALUES ($1, $2) ON CONFLICT (name) DO NOTHING", item.Product, item.Price);
            }
            using (var check = Command(transaction, "SELECT total_won FROM tradepro.sale_balances WHERE id = $1", id))
            {
                if (check.ExecuteScalar() is not long total || total != sale.Total)
                    throw new InvalidDataException("입력한 전표 합계와 PostgreSQL에서 계산한 합계가 다릅니다.");
            }
            transaction.Commit();
            return number;
        }

        public string InsertPurchase(Purchase purchase)
        {
            using var command = source.CreateCommand("""
                INSERT INTO tradepro.purchases(purchase_date, supplier, total_won)
                VALUES ($1, $2, $3) RETURNING id::text
                """);
            Parameters(command, DateOnly.FromDateTime(purchase.Date), purchase.Supplier, purchase.Total);
            return (string?)command.ExecuteScalar() ?? throw new InvalidDataException("새 매입전표의 번호를 확인할 수 없습니다.");
        }

        public void RecordCash(CashEntry entry, long previous)
        {
            using var connection = source.OpenConnection();
            using var transaction = connection.BeginTransaction();
            if (entry.IsReceipt)
            {
                using var sale = Command(transaction, """
                    SELECT id FROM tradepro.sales WHERE number = $1 AND paid_won = $2 AND customer = $3 FOR UPDATE
                    """, entry.Number, previous, entry.Customer);
                if (sale.ExecuteScalar() is not long id)
                    throw new InvalidDataException("매출전표의 입금액 또는 거래처가 변경되었습니다.");
                using var payment = Command(transaction, "SELECT tradepro.receive_payment($1, $2)", id, entry.Amount);
                payment.ExecuteScalar();
            }
            else
            {
                if (!long.TryParse(entry.Number, out var id)) throw new InvalidDataException("매입전표 번호가 올바르지 않습니다.");
                var changed = Run(transaction, """
                    UPDATE tradepro.purchases SET paid_won = paid_won + $1
                    WHERE id = $2 AND paid_won = $3 AND supplier = $4 AND $1 BETWEEN 1 AND balance_won
                    """, entry.Amount, id, previous, entry.Customer);
                if (changed != 1) throw new InvalidDataException("매입전표의 지급액 또는 거래처가 변경되었거나 잔액이 부족합니다.");
            }
            Run(transaction, """
                INSERT INTO tradepro.app_cash_entries(entry_date, customer, invoice_number, amount, is_receipt)
                VALUES ($1, $2, $3, $4, $5)
                """, DateOnly.FromDateTime(entry.Date!.Value), entry.Customer, entry.Number, entry.Amount, entry.IsReceipt);
            transaction.Commit();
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

        public void SaveProduct(string name, int price)
        {
            using var command = source.CreateCommand("""
                INSERT INTO tradepro.app_products(name, price) VALUES ($1, $2)
                ON CONFLICT (name) DO UPDATE SET price = excluded.price
                """);
            Parameters(command, name, price);
            command.ExecuteNonQuery();
        }

        public void Dispose() => source.Dispose();

        private static DateTime Date(NpgsqlDataReader row, int index)
        {
            var date = row.GetFieldValue<DateOnly>(index);
            if (date > DateOnly.MaxValue.AddDays(-30)) throw new InvalidDataException("지원 범위를 벗어난 거래일자가 있습니다.");
            return date.ToDateTime(TimeOnly.MinValue);
        }

        private static int Run(NpgsqlTransaction transaction, string sql, params object[] values)
        {
            using var command = Command(transaction, sql, values);
            return command.ExecuteNonQuery();
        }

        private static void Query(NpgsqlTransaction transaction, string sql, Action<NpgsqlDataReader> visit)
        {
            using var command = Command(transaction, sql);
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
