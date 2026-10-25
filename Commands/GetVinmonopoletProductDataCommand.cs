using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Globalization;
using Newtonsoft.Json.Linq;

public static class GetVinmonopoletProductsDataCommand
{
    public static void ExecuteAsync()
    {
        if (Config.jsonProductsDirectory == null)
        {
            throw new InvalidOperationException("Config.jsonProductsDirectory is not set.");
        }

        if (Config.Categories == null || Config.Categories.Count == 0)
        {
            throw new InvalidOperationException("Config.Categories is not set or is empty.");
        }

        Console.WriteLine("Config.Categories:");
        using var connection = new SQLiteConnection($"Data Source={Config.databaseFilePath};Version=3;");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var categoriesList = new List<KeyValuePair<string, int>>(Config.Categories);
        for (int i = 0; i < categoriesList.Count; i++)
        {
            var category = categoriesList[i];
            Console.WriteLine($"Key: {category.Key}, Value: {category.Value}");
        }

        for (int i = 0; i < categoriesList.Count; i++)
        {
            var category = categoriesList[i];

            if (category.Key == null)
            {
                throw new InvalidOperationException("Category key is null.");
            }
            int fileNo = 0;

            while (true)
            {
                var jsonFilePath = $"{Config.jsonProductsDirectory}/{category.Key}_{fileNo}.json";
                if (!File.Exists(jsonFilePath))
                {
                    throw new InvalidDataException($"Missing page {jsonFilePath}; import rolled back. Download all pages first.");
                }
                Console.Write($"\r{new string(' ', 50)}"); // Clear line
                Console.Write($"\r{jsonFilePath}"); // Print the variable
                // Read and parse the JSON file
                string jsonData = File.ReadAllText(jsonFilePath);
                JObject jsonObject = JObject.Parse(jsonData);
                
                JToken? productsToken = jsonObject["products"];
                if (productsToken is JArray products)
                {
                    if (products.Count == 0)
                        break;
                    ExtractProducts(category.Value, products, connection, transaction);
                }
                else
                {
                    // Handle the case where products is null or not a JArray
                    Console.WriteLine("Products data is missing or invalid.");
                    throw new InvalidOperationException("Products data is missing or invalid.");
                }

                fileNo++;
            }
        }
        transaction.Commit();
    }

    internal static int ExtractProducts(int type, JArray products, SQLiteConnection connection, SQLiteTransaction transaction)
    {
        // Extract product details
        var productList = new List<VinoProduct>();
        foreach (var product in products)
        {
            if (product is not JObject item)
                throw new InvalidDataException("Product must be a JSON object.");
            var productCode = item["code"]?.ToString();
            if (!long.TryParse(productCode, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw new InvalidDataException("Product code is missing or invalid.");

            var productName = product["name"]?.ToString();
            if (string.IsNullOrWhiteSpace(productName))
            {
                throw new InvalidDataException($"Product name is missing for product with id: {id}");
            }
            if (product["alcohol"] == null || product["volume"] == null || product["price"] == null)
            {
                Console.WriteLine($"Product with id: {id} is missing alcohol, volume or price data.");
            }
            var alcohol = (item["alcohol"] is JObject alcoholObject ? alcoholObject["value"] : item["alcohol"])?.ToString();
            var volume = (item["volume"] is JObject volumeObject
                ? volumeObject["formattedValue"] ?? volumeObject["value"] : item["volume"])?.ToString();
            var priceToken = item["price"] is JObject priceObject ? priceObject["value"] : item["price"];
                var priceText = priceToken is JValue priceValueToken
                ? Convert.ToString(priceValueToken.Value, CultureInfo.InvariantCulture) : null;
                if (!decimal.TryParse(priceText, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var priceValue) || priceValue < 0
                    || priceValue > int.MaxValue / 100m || priceValue * 100 != decimal.Truncate(priceValue * 100))
                throw new InvalidDataException($"Product {id} has a missing or invalid price; import rolled back.");
            var price = ((int)(priceValue * 100)).ToString(CultureInfo.InvariantCulture);

            productList.Add(new VinoProduct
            {
                id = id,
                type = type,
                name = productName,
                volume = volume ?? "0",
                alcohol = alcohol ?? "0",
                price = price
            });
        }
        InsertProductsIntoDatabase(productList, connection, transaction);
        return productList.Count;
    }

    private static void InsertProductsIntoDatabase(List<VinoProduct> products, SQLiteConnection connection, SQLiteTransaction transaction)
    {
            foreach (var product in products)
            {
                string insertQuery = @"
                    INSERT INTO vino (id, type, name, volume, alcohol, price)
                    VALUES (@id, @type, @name, @volume, @alcohol, @price)
                    ON CONFLICT(id) DO UPDATE SET
                        type = excluded.type, name = excluded.name,
                        volume = excluded.volume, alcohol = excluded.alcohol, price = excluded.price";

                using (var command = new SQLiteCommand(insertQuery, connection, transaction))
                {
                    command.Parameters.AddWithValue("@id", product.id);
                    command.Parameters.AddWithValue("@type", product.type);
                    command.Parameters.AddWithValue("@name", product.name);
                    command.Parameters.AddWithValue("@volume", product.volume);
                    command.Parameters.AddWithValue("@alcohol", product.alcohol);
                    command.Parameters.AddWithValue("@price", product.price);
                    command.ExecuteNonQuery();
                }
            }
    }
}

public class VinoProduct
{
    public long id { get; set; }
    public int type { get; set; }
    public string name { get; set; } = "";
    public string volume { get; set; } = "";
    public string alcohol { get; set; } = "";
    public string price { get; set; } = "";
}