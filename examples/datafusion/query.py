import argparse
from pathlib import Path

from datafusion import SessionContext


def main():
    parser = argparse.ArgumentParser(description="Query PocketCsvReader Arrow exports with DataFusion.")
    parser.add_argument("sql_file", type=Path, help="File containing one SQL statement")
    parser.add_argument("tables", nargs="+", metavar="NAME=ARROW_FILE")
    args = parser.parse_args()

    context = SessionContext()
    names = set()
    for table in args.tables:
        name, separator, path = table.partition("=")
        if not separator or not name or not path or name in names:
            parser.error(f"expected a unique NAME=ARROW_FILE binding, got {table!r}")
        context.register_arrow(name, Path(path).resolve().as_uri())
        names.add(name)

    context.sql(args.sql_file.read_text(encoding="utf-8")).show()


if __name__ == "__main__":
    main()
